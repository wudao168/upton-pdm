<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue'
import { Download, Upload } from '@lucide/vue'
import { ElMessage } from '../statusMessage'
import { commitProjectOplImport, previewProjectOplImport } from '../api'
import type { OplImportPreview } from '../projectOpl'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{ projectId: string; token: string; downloadTemplate: () => void }>()
const emit = defineEmits<{ close: []; saved: [] }>()
const input = ref<HTMLInputElement>()
const fileName = ref('')
const preview = ref<OplImportPreview>()
const pending = ref(false)
const committing = ref(false)
const error = ref('')
let controller: AbortController | undefined
let unmounted = false

const labels = { add: '新增', skip: '跳过', error: '待修正' } as const
const counts = computed(() => {
  const count = { add: 0, skip: 0, error: 0 }
  preview.value?.rows.forEach(row => count[row.state]++)
  return count
})

async function previewFile(event: Event) {
  const field = event.target as HTMLInputElement
  const file = field.files?.[0]
  field.value = ''
  if (!file || committing.value) return
  controller?.abort()
  const current = new AbortController()
  controller = current
  preview.value = undefined
  fileName.value = file.name
  error.value = ''
  pending.value = true
  try {
    const result = await previewProjectOplImport(props.projectId, file, props.token, current.signal)
    if (!current.signal.aborted) preview.value = result
  } catch (cause) {
    if (!current.signal.aborted)
      error.value = userErrorMessage(cause instanceof Error ? cause.message : '读取 Excel 失败，请重试。')
  } finally {
    if (!current.signal.aborted) pending.value = false
  }
}

async function confirmImport() {
  if (pending.value || committing.value || !preview.value?.canCommit) return
  committing.value = true
  error.value = ''
  try {
    const result = await commitProjectOplImport(props.projectId, preview.value.previewId, props.token)
    if (unmounted) return
    ElMessage.success(`已新增 ${result.added} 条 OPL，跳过 ${result.skipped} 条已有记录。`)
    emit('saved')
  } catch (cause) {
    if (!unmounted) error.value = userErrorMessage(cause instanceof Error ? cause.message : '导入失败，请重试。')
  } finally {
    committing.value = false
  }
}

onBeforeUnmount(() => {
  unmounted = true
  controller?.abort()
})
</script>

<template>
  <el-dialog :model-value="true" title="导入 OPL" width="min(920px, calc(100vw - 24px))"
    :close-on-click-modal="false" :close-on-press-escape="!committing" :show-close="!committing" @close="emit('close')">
    <div class="opl-import-toolbar">
      <button type="button" class="pdm-secondary-action" :disabled="committing" @click="downloadTemplate"><Download :size="14" />下载模板</button>
      <button type="button" class="pdm-primary-action" :disabled="pending || committing" @click="input?.click()"><Upload :size="14" />选择文件</button>
      <input ref="input" type="file" accept=".xlsx" aria-label="选择 OPL 文件" hidden @change="previewFile">
      <span v-if="fileName" class="opl-import-filename" :title="fileName">{{ fileName }}</span>
    </div>
    <p>可上传导出的 OPL 或填写后的空白模板。新增行的序号请留空，已有序号会跳过。</p>
    <p v-if="error" class="opl-import-error" role="alert">{{ error }}</p>
    <p v-if="pending" role="status">正在校验 Excel…</p>
    <template v-if="preview">
      <p role="status">新增 {{ counts.add }} 条 · 跳过 {{ counts.skip }} 条 · 待修正 {{ counts.error }} 条</p>
      <p v-if="counts.error">请在 Excel 修正标出的行，再重新上传。</p>
      <div class="pdm-table-scroll opl-import-preview">
        <table class="pdm-project-table" aria-label="OPL 导入预览">
          <thead><tr><th>行号</th><th>结果</th><th>项目号</th><th>问题描述</th><th>负责人</th><th>说明</th></tr></thead>
          <tbody>
            <tr v-for="(row, index) in preview.rows" :key="index">
              <td>{{ row.line }}</td><td :class="{ 'opl-import-error': row.state === 'error' }">{{ labels[row.state] }}</td>
              <td>{{ row.project || '—' }}</td><td>{{ row.description || '—' }}</td>
              <td>{{ row.owner || '—' }}</td><td>{{ row.message || '—' }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </template>
    <template #footer>
      <button type="button" class="pdm-secondary-action" :disabled="committing" @click="emit('close')">取消</button>
      <button type="button" class="pdm-primary-action" :disabled="pending || committing || !preview?.canCommit"
        @click="confirmImport">{{ committing ? '导入中…' : '确认导入' }}</button>
    </template>
  </el-dialog>
</template>

<style scoped>
.opl-import-toolbar { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; }
.opl-import-filename { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.opl-import-preview { max-height: min(46vh, 420px); overflow: auto; }
.opl-import-preview table { min-width: 620px; }
.opl-import-preview td { white-space: normal; overflow-wrap: anywhere; }
.opl-import-error { color: var(--pdm-danger, #c4332b); }
</style>
