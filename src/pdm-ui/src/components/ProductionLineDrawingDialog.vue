<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue'
import PdfDrawingViewer from './PdfDrawingViewer.vue'
import NameplateContentPanel from './NameplateContentPanel.vue'
import { downloadProductionDrawingFile, listProductionDrawings, readProductionDrawingPreview } from '../api'
import type { ProductionDrawingItem, ProductionDrawingModelFile } from '../types'
import type { ProductionLine, ProductionReleaseState } from '../productionTracking'
import { ElMessage } from '../statusMessage'
import { userErrorMessage } from '../userErrorMessage'
import { drawingsForProductionLine, productionDrawingKey } from '../productionDrawingSelection'

const props = defineProps<{ token: string; state: ProductionReleaseState; line: ProductionLine; action: 'preview' | 'download'; canLookup?: boolean }>()
const emit = defineEmits<{ close: []; history: [drawing: string] }>()
const drawings = ref<ProductionDrawingItem[]>([]), loading = ref(true), pending = ref(false), error = ref(''), url = ref('')
const selected = ref<ProductionDrawingItem>()
let disposed = false, generation = 0
onBeforeUnmount(() => { disposed = true; generation++; if (url.value) URL.revokeObjectURL(url.value) })
function failure(cause: unknown) { error.value = userErrorMessage(cause instanceof Error ? cause.message : '图纸读取失败，请刷新后重试。') }
async function preview(item: ProductionDrawingItem) {
  const current = ++generation
  pending.value = true; error.value = ''; selected.value = item
  if (url.value) { URL.revokeObjectURL(url.value); url.value = '' }
  try {
    const blob = await readProductionDrawingPreview(item, props.token)
    if (!disposed && current === generation) url.value = URL.createObjectURL(blob)
  } catch (cause) { if (!disposed && current === generation) failure(cause) }
  finally { if (!disposed && current === generation) pending.value = false }
}
async function download(item: ProductionDrawingItem, model?: ProductionDrawingModelFile) {
  if (!item.isCurrent && !window.confirm('该图纸已被替代，确定下载历史版 ' + item.revision + '？')) return
  pending.value = true; error.value = ''
  try {
    if (model) await downloadProductionDrawingFile(item, 'Step', props.token, undefined, model)
    else await downloadProductionDrawingFile(item, 'Pdf', props.token)
    if (!disposed) ElMessage.success(`正式 ${model ? 'STEP' : 'PDF'} 已交给浏览器保存`)
  } catch (cause) { if (!disposed && !(cause instanceof DOMException && cause.name === 'AbortError')) failure(cause) }
  finally { if (!disposed) pending.value = false }
}
onMounted(async () => {
  if (props.line.nameplateContent) { loading.value = false; return }
  try {
    const items = await listProductionDrawings(props.token, true, props.state.projectId)
    if (disposed) return
    drawings.value = drawingsForProductionLine(items, props.state, props.line)
    if (!drawings.value.length) error.value = '该物料在此发布包中没有可用的正式图纸，请在接图分配中查图核对。'
    else if (props.action === 'preview' && drawings.value.length === 1 && drawings.value[0].pdfReady)
      await preview(drawings.value[0])
  } catch (cause) { if (!disposed) failure(cause) }
  finally { if (!disposed) loading.value = false }
})
</script>

<template>
  <el-dialog :model-value="true" class="production-line-drawing-dialog" :title="line.nameplateContent ? '铭牌内容' : '正式图纸'" :width="line.nameplateContent ? 'min(620px, calc(100vw - 24px))' : 'min(1440px, calc(100vw - 24px))'" @update:model-value="!$event && emit('close')">
    <NameplateContentPanel v-if="line.nameplateContent" :content="line.nameplateContent" />
    <section v-else class="production-line-drawings" aria-label="物料正式图纸">
      <p class="production-line-drawings__context" :title="`${state.packageNumber} · ${line.drawingNumber} · ${line.name}`">{{ state.packageNumber }} · {{ line.drawingNumber }} · {{ line.name }}</p>
      <p v-if="loading" role="status">正在读取发布包图纸…</p><p v-if="error" role="alert">{{ error }}</p>
      <p v-if="pending" role="status">正在读取正式图纸，请稍候…</p>
      <PdfDrawingViewer :url="url" fill-height><template #toolbar><div class="production-line-drawings__files"><div v-for="item in drawings" :key="productionDrawingKey(item)"><strong>{{ item.drawingNumber }} · {{ item.revision }}</strong><span v-if="!item.isCurrent">历史正式版</span><span v-if="!item.pdfReady">PDF 待转换</span><template v-else><el-button :disabled="pending" @click="preview(item)">预览</el-button><el-button :disabled="pending" @click="download(item)">下载 PDF</el-button></template><span v-if="!item.modelFiles?.length">未关联发布包冻结模型，请联系项目负责人核对</span><template v-for="model in item.modelFiles" :key="model.documentId"><el-button v-if="model.stepReady && model.versionId" :disabled="pending" :title="model.drawingNumber" @click="download(item, model)">下载 STEP{{ item.modelFiles!.length > 1 ? ` · ${model.drawingNumber}` : '' }}</el-button><span v-else>{{ model.drawingNumber }} · STEP 待转换</span></template></div></div></template></PdfDrawingViewer>
      <small v-if="selected?.legacyUnverified">历史图面未校验，图面标记可能与系统记录不同。</small>
    </section>
    <template #footer><el-button v-if="canLookup && !line.nameplateContent" @click="emit('history', line.drawingNumber)">历史正式版</el-button><el-button @click="emit('close')">关闭</el-button></template>
  </el-dialog>
</template>

<style scoped>
:global(.el-overlay-dialog > .el-dialog.production-line-drawing-dialog){padding:0}:global(body .el-overlay-dialog > .production-line-drawing-dialog .el-dialog__body){display:flex;min-height:0;overflow:hidden;padding:8px 12px}.production-line-drawings{display:flex;flex:1;flex-direction:column;min-width:0;min-height:0;font-size:12px}.production-line-drawings>p{flex-shrink:0;margin:0 0 6px;color:var(--pdm-muted)}.production-line-drawings__context{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.production-line-drawings [role=alert]{color:var(--pdm-danger)}.production-line-drawings__files{display:flex;flex-wrap:wrap;align-items:center;gap:6px 12px;margin-right:auto}.production-line-drawings__files>div{display:flex;flex-wrap:wrap;align-items:center;gap:6px}.production-line-drawings__files strong{white-space:nowrap}.production-line-drawings__files span,.production-line-drawings>small{color:var(--pdm-muted)}.production-line-drawings>small{flex-shrink:0;margin-top:4px}
</style>
