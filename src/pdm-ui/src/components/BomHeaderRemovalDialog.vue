<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { previewBomHeaderRemoval, removeBomHeader } from '../api'
import type { BomHeaderMaterialDirectoryItem, BomHeaderRemovalPreview } from '../types'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{ row: BomHeaderMaterialDirectoryItem; kindLabel: string; token: string }>()
const emit = defineEmits<{ closed: []; updated: [] }>()
const { projectId, kind, materialId, materialCode } = props.row
const target = { projectId, kind, materialId }
const open = ref(true)
const checking = ref(false)
const saving = ref(false)
const error = ref('')
const confirmation = ref('')
const preview = ref<BomHeaderRemovalPreview>()
const scope = new AbortController()
const actions = {
  DeleteBoth: { button: '确认删除', warning: '先删除 U9C 料品，回查确认不存在后，再删除 PLM 料品及项目绑定。此操作无法撤销。' },
  DeleteLocal: { button: '确认删除', warning: 'U9C 未找到该料品。再次核实后将删除 PLM 料品及项目绑定。此操作无法撤销。' },
  UnlinkOnly: { button: '确认解除', warning: '历史料号仅解除当前项目绑定，保留 PLM 料品及 U9C 数据。' },
  Blocked: undefined,
}
const action = computed(() => {
  const result = preview.value
  if (!result?.canRemove || !result.stamp || result.blockers.length || error.value) return
  return actions[result.action]
})
const canSubmit = computed(() => !!action.value && !!materialCode && confirmation.value === materialCode
  && !checking.value && !saving.value && open.value)

async function inspect() {
  if (checking.value || saving.value || !props.row.canInspectRemoval) return
  checking.value = true
  error.value = confirmation.value = ''
  preview.value = undefined
  try {
    const result = await previewBomHeaderRemoval(target, props.token, scope.signal)
    if (scope.signal.aborted) return
    if (!result?.materialCode || result.materialCode !== materialCode) {
      error.value = '料号已变化或缺失，请关闭窗口并刷新列表后重试。'
      emit('updated')
      return
    }
    preview.value = result
  } catch (reason) {
    if (!scope.signal.aborted) error.value = reason instanceof Error ? userErrorMessage(reason.message) : '核对失败，请重新核对。'
  } finally {
    checking.value = false
  }
}

async function submit() {
  if (!canSubmit.value || !preview.value?.stamp || !props.row.canInspectRemoval) return
  saving.value = true
  try {
    const result = await removeBomHeader({ ...target, stamp: preview.value.stamp, materialCode: confirmation.value }, props.token)
    if (scope.signal.aborted) return
    ElMessage.success(result.message)
    open.value = false
  } catch (reason) {
    if (scope.signal.aborted) return
    // 网络中断时两端状态可能已改变，不允许继续使用本次核对结果。
    confirmation.value = ''
    preview.value = undefined
    error.value = (reason instanceof Error ? userErrorMessage(reason.message) : '未能确认操作结果。') + ' 请重新核对两端状态后再操作。'
  } finally {
    saving.value = false
    if (!scope.signal.aborted) emit('updated')
  }
}
onMounted(inspect)
onBeforeUnmount(() => scope.abort())
</script>

<template>
  <el-dialog v-model="open" title="BOM 料号安全删除" width="min(540px, 94vw)" append-to-body align-center
    :close-on-click-modal="false" :close-on-press-escape="!saving" :show-close="!saving" @closed="emit('closed')">
    <div class="bom-removal">
      <div class="bom-removal__target">
        <span>{{ row.projectCode }}<template v-if="row.subprojectCode && row.subprojectCode !== '—'"> / {{ row.subprojectCode }}</template> · {{ row.projectName }} · {{ kindLabel }}</span>
        <strong>{{ materialCode }} · {{ row.materialName }}</strong>
      </div>
      <p v-if="checking" role="status">正在核对 PLM 引用、发布历史和 U9C 料品…</p>
      <el-alert v-if="error" type="error" :title="error" :closable="false" show-icon />
      <template v-if="preview">
        <section v-for="(lines, system) in { PLM: preview.plmChecks, U9C: preview.u9Checks }" :key="system">
          <strong>{{ system }} 核对结果</strong>
          <ul v-if="lines.length"><li v-for="(line, i) in lines" :key="i">{{ line }}</li></ul>
          <p v-else>未提供核对明细</p>
        </section>
        <template v-if="action">
          <el-alert type="warning" :title="action.warning" :closable="false" show-icon />
          <label>请输入完整料号以确认
            <el-input v-model="confirmation" aria-label="输入完整料号以确认" autocomplete="off" :disabled="saving"
              :placeholder="materialCode" />
          </label>
        </template>
        <el-alert v-else type="error" title="当前无法删除" :closable="false" show-icon>
          <ul><li v-for="(reason, i) in preview.blockers" :key="i">{{ reason }}</li></ul>
          <p>请先处理以上问题。如需保留历史记录，可考虑停用料品。</p>
        </el-alert>
      </template>
    </div>
    <template #footer>
      <el-button :disabled="saving" @click="open = false">取消</el-button>
      <el-button v-if="action" type="danger" class="pdm-danger-action" :disabled="!canSubmit" :loading="saving" @click="submit">{{ action.button }}</el-button>
      <el-button v-else :disabled="checking" @click="inspect">重新核对</el-button>
    </template>
  </el-dialog>
</template>

<style scoped>
.bom-removal { display:grid; gap:14px; max-height:60vh; overflow:auto; overflow-wrap:anywhere; font-size:var(--pdm-font-size-body); line-height:1.6 }
.bom-removal__target { display:grid; gap:3px; padding-bottom:10px; border-bottom:1px solid var(--pdm-container-border, var(--pdm-border)) }
.bom-removal__target span { color:var(--pdm-text-muted) }
.bom-removal strong { font-size:var(--pdm-font-size-heading); color:var(--pdm-text) }
.bom-removal ul { margin:3px 0 0; padding-left:1.4em }
.bom-removal p { margin:0 }
.bom-removal label { display:grid; gap:5px; padding:1px }
</style>
