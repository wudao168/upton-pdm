<script setup lang="ts">
import { onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { PdmApiError, readProjectSpreadsheetPreview, type ProjectSpreadsheetPreviewPage } from '../api'

const props = defineProps<{ projectId: string; fileId: string; token: string; expectedVersionId?: string; versionId?: string }>()
const result = shallowRef<ProjectSpreadsheetPreviewPage>()
const loading = ref(false)
const error = ref('')
let controller: AbortController | undefined
let requested = { sheet: 0, firstRow: 1, firstColumn: 1 }

async function read(sheet: number, firstRow = 1, firstColumn = 1) {
  controller?.abort()
  const current = new AbortController()
  controller = current
  requested = { sheet, firstRow, firstColumn }
  loading.value = true
  error.value = ''
  try {
    const page = await readProjectSpreadsheetPreview(props.projectId, props.fileId, props.token, {
      ...requested, expectedVersionId: props.expectedVersionId, versionId: props.versionId,
    }, current.signal)
    if (!current.signal.aborted) result.value = page
  } catch (cause) {
    if (current.signal.aborted) return
    result.value = undefined
    error.value = cause instanceof PdmApiError
      ? cause.status === 403 ? '当前账号无权预览这个项目文件。' : cause.message
      : 'Excel 预览加载失败，请稍后重试。'
  } finally {
    if (!current.signal.aborted) loading.value = false
  }
}

function columnName(index: number) {
  let label = ''
  for (let value = index; value > 0; value = Math.floor((value - 1) / 26)) {
    label = String.fromCharCode(65 + (value - 1) % 26) + label
  }
  return label
}

function moveRows(firstRow: number | null) {
  if (firstRow !== null && result.value) void read(result.value.sheet, firstRow, requested.firstColumn)
}
function moveColumns(firstColumn: number | null) {
  if (firstColumn !== null && result.value) void read(result.value.sheet, requested.firstRow, firstColumn)
}
watch(() => [props.projectId, props.fileId, props.token, props.expectedVersionId, props.versionId], () => {
  result.value = undefined
  void read(0)
}, { immediate: true })
onBeforeUnmount(() => controller?.abort())
</script>

<template>
  <section class="pdm-spreadsheet-preview" aria-label="Excel 表格预览" :aria-busy="loading">
    <p v-if="loading && !result" role="status">正在读取工作表…</p>
    <div v-else-if="error" class="pdm-spreadsheet-preview__toolbar" role="alert">
      <span>{{ error }}</span>
      <button type="button" class="pdm-secondary-action" @click="read(requested.sheet, requested.firstRow, requested.firstColumn)">重试</button>
    </div>
    <template v-if="result">
      <div class="pdm-spreadsheet-preview__toolbar">
        <span>工作表</span>
        <el-select :model-value="result.sheet" aria-label="工作表" :disabled="loading" @update:model-value="read(Number($event))">
          <el-option v-for="(name, index) in result.sheets" :key="index" :label="name" :value="index" />
        </el-select>
        <span v-if="loading" role="status">正在读取工作表…</span>
      </div>
      <div v-if="result.rows.length && result.columns.length" class="pdm-spreadsheet-preview__scroll">
        <table :aria-label="result.sheets[result.sheet]">
          <thead><tr><th scope="col">行号</th><th v-for="column in result.columns" :key="column" scope="col">{{ columnName(column) }}</th></tr></thead>
          <tbody>
            <tr v-for="row in result.rows" :key="row.number">
              <th scope="row">{{ row.number }}</th>
              <template v-for="(cell, index) in row.cells" :key="index">
                <td v-if="cell" :rowspan="cell.rowSpan" :colspan="cell.columnSpan"><span>{{ cell.text }}</span></td>
              </template>
            </tr>
          </tbody>
        </table>
      </div>
      <p v-else>此页没有可预览的单元格。</p>
      <footer v-if="result.previousRow || result.nextRow || result.previousColumn || result.nextColumn" class="pdm-spreadsheet-preview__toolbar">
        <el-button v-if="result.previousRow || result.nextRow" :disabled="loading || result.previousRow === null" @click="moveRows(result.previousRow)">上一组行</el-button>
        <el-button v-if="result.previousRow || result.nextRow" :disabled="loading || result.nextRow === null" @click="moveRows(result.nextRow)">下一组行</el-button>
        <el-button v-if="result.previousColumn || result.nextColumn" :disabled="loading || result.previousColumn === null" @click="moveColumns(result.previousColumn)">上一组列</el-button>
        <el-button v-if="result.previousColumn || result.nextColumn" :disabled="loading || result.nextColumn === null" @click="moveColumns(result.nextColumn)">下一组列</el-button>
      </footer>
    </template>
  </section>
</template>

<style scoped>
.pdm-spreadsheet-preview { display: grid; gap: 8px; min-width: 0; padding: 4px 0; }
.pdm-spreadsheet-preview__toolbar { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
.pdm-spreadsheet-preview__toolbar :deep(.el-select) { width: min(220px, 100%); }
.pdm-spreadsheet-preview__scroll {
  min-width: 0; max-height: min(66vh, 680px); overflow: auto;
  border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 8px;
}
.pdm-spreadsheet-preview table { min-width: 100%; width: max-content; border-collapse: separate; border-spacing: 0; }
.pdm-spreadsheet-preview :is(td, th) {
  padding: 5px 9px; vertical-align: middle; text-align: center;
  border-inline-end: 1px solid var(--pdm-border); border-bottom: 1px solid var(--pdm-border);
}
.pdm-spreadsheet-preview th { background: var(--pdm-table-header, var(--pdm-surface-muted)); font-size: var(--pdm-font-size-heading); }
.pdm-spreadsheet-preview thead th { position: sticky; top: 0; z-index: 1; }
.pdm-spreadsheet-preview td { min-width: 70px; font-size: var(--pdm-font-size-body); }
.pdm-spreadsheet-preview td span { display: block; max-width: 320px; overflow-wrap: anywhere; white-space: pre-wrap; }
</style>
