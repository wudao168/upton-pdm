<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { commitStandardLibraryExcel, downloadStandardLibraryTemplate, previewStandardLibraryExcel } from '../api'
import type { StandardLibraryExcelRow } from '../types'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{ token: string; canEdit: boolean }>()
const open = defineModel<boolean>({ required: true })
const emit = defineEmits<{ saved: [] }>()

const filePicker = ref<HTMLInputElement>()
const fileName = ref('')
const previewId = ref('')
const rows = ref<StandardLibraryExcelRow[]>([])
const error = ref('')
const busy = ref<'preview' | 'commit' | 'template' | ''>('')
const ready = computed(() => rows.value.filter(row => row.status === 'New' || row.status === 'Update').length)
const failed = computed(() => rows.value.filter(row => row.status === 'Failed').length)
const saved = computed(() => rows.value.filter(row => row.status === 'Saved').length)
const unchanged = computed(() => rows.value.filter(row => row.status === 'Unchanged').length)
const statusLabels = { New: '新增', Update: '更新', Unchanged: '无变化', Failed: '异常', Saved: '已保存' }

watch(open, value => {
  if (!value) {
    fileName.value = ''
    previewId.value = ''
    rows.value = []
    error.value = ''
  }
})

async function downloadTemplate() {
  busy.value = 'template'
  error.value = ''
  try {
    await downloadStandardLibraryTemplate(props.token)
  } catch (reason) {
    error.value = userErrorMessage(reason instanceof Error ? reason.message : '模板下载失败。')
  } finally {
    busy.value = ''
  }
}

async function pickFile(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file || busy.value) return
  fileName.value = file.name
  previewId.value = ''
  rows.value = []
  error.value = ''
  if (!/\.xlsx$/i.test(file.name) || file.size === 0 || file.size > 2 * 1024 * 1024) {
    error.value = '请选择不超过 2 MB 的有效 .xlsx 文件。'
    return
  }
  busy.value = 'preview'
  try {
    const preview = await previewStandardLibraryExcel(file, props.token)
    previewId.value = preview.id
    rows.value = preview.rows
  } catch (reason) {
    error.value = userErrorMessage(reason instanceof Error ? reason.message : 'Excel 预览失败。')
  } finally {
    busy.value = ''
  }
}

async function commit() {
  if (busy.value || !previewId.value || !ready.value) return
  const id = previewId.value
  previewId.value = ''
  busy.value = 'commit'
  error.value = ''
  try {
    rows.value = await commitStandardLibraryExcel(id, props.token)
  } catch (reason) {
    error.value = userErrorMessage(reason instanceof Error ? reason.message : '导入未完成，请刷新列表核对后重新预览。')
  } finally {
    busy.value = ''
    emit('saved')
  }
}
</script>

<template>
  <el-dialog v-model="open" title="Excel 导入标准物料" width="min(1150px, calc(100vw - 32px))"
    :close-on-click-modal="false" :close-on-press-escape="!busy" :show-close="!busy">
    <p>料号按文本填写。名称、型号、品牌用于核对主档。分类按“一级/二级”填写，空白字段保留现有资料。</p>
    <p v-if="!canEdit">当前账号可导入标准物料，选型建议请留空。</p>
    <div class="pdm-toolbar spreadsheet-toolbar">
      <el-button :loading="busy === 'template'" :disabled="!!busy" @click="downloadTemplate">下载模板</el-button>
      <el-button type="primary" :loading="busy === 'preview'" :disabled="!!busy" @click="filePicker?.click()">选择文件</el-button>
      <input ref="filePicker" type="file" hidden accept=".xlsx" aria-label="选择标准物料 Excel 文件" @change="pickFile" />
      <span v-if="fileName" :title="fileName">{{ fileName }}</span>
    </div>
    <el-alert v-if="error" :title="error" type="error" :closable="false" />
    <template v-if="rows.length">
      <p role="status">
        <template v-if="previewId">待保存 {{ ready }} 行，</template>
        <template v-else>已保存 {{ saved }} 行，</template>
        无变化 {{ unchanged }} 行，异常 {{ failed }} 行。
      </p>
      <el-table :data="rows" stripe max-height="400">
        <el-table-column prop="input.line" label="行号" width="58" />
        <el-table-column label="状态" width="70"><template #default="{ row }">{{ statusLabels[row.status as keyof typeof statusLabels] }}</template></el-table-column>
        <el-table-column prop="input.category" label="分类" min-width="104" show-overflow-tooltip />
        <el-table-column prop="input.name" label="物料名称" min-width="107" show-overflow-tooltip />
        <el-table-column prop="input.materialCode" label="料号" min-width="103" show-overflow-tooltip />
        <el-table-column prop="input.model" label="型号" min-width="84" show-overflow-tooltip />
        <el-table-column prop="input.brand" label="品牌" min-width="70" show-overflow-tooltip />
        <el-table-column prop="input.remark" label="备注说明" min-width="105" show-overflow-tooltip />
        <el-table-column prop="input.selectionAdvice" label="选型建议" min-width="103" show-overflow-tooltip />
        <el-table-column prop="message" label="处理结果" min-width="175" show-overflow-tooltip />
      </el-table>
    </template>
    <template #footer>
      <el-button :disabled="!!busy" @click="open = false">关闭</el-button>
      <el-button v-if="previewId || busy === 'commit'" type="primary" :loading="busy === 'commit'"
        :disabled="!ready || !!busy" @click="commit">确认导入</el-button>
    </template>
  </el-dialog>
</template>

<style scoped>
.spreadsheet-toolbar { margin-block: 12px; flex-wrap: wrap; }
.spreadsheet-toolbar span { overflow-wrap: anywhere; }
</style>
