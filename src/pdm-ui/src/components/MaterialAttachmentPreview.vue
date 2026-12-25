<script setup lang="ts">
import { computed, defineAsyncComponent, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { X } from '@lucide/vue'
import { PdmApiError, readMaterialAttachmentBlob } from '../api'
import { materialAttachmentPreviewKind } from '../materialAttachmentPreview'
import type { MaterialAttachment } from '../types'

const PdfDrawingViewer = defineAsyncComponent({ loader: () => import('./PdfDrawingViewer.vue'), onError: viewerLoadFailed, errorComponent: () => null })
const StepPreviewViewer = defineAsyncComponent({ loader: () => import('./StepPreviewViewer.vue'), onError: viewerLoadFailed, errorComponent: () => null })
const props = defineProps<{ materialId: string; file: MaterialAttachment; token: string }>()
const emit = defineEmits<{ close: []; download: [] }>()
const kind = computed(() => materialAttachmentPreviewKind(props.file.originalFileName))
const url = ref('')
const stepBytes = shallowRef<ArrayBuffer>()
const views = [
  { value: 'fit', label: '适应窗口' },
  { value: 'front', label: '正视' },
  { value: 'top', label: '俯视' },
  { value: 'isometric', label: '等轴测' },
] as const
const stepViewer = ref<{ setView: (view: (typeof views)[number]['value']) => void }>()
const loading = ref(false)
const error = ref('')
const canRetry = ref(false)
let request: AbortController | undefined

function clearPreview() {
  request?.abort()
  request = undefined
  if (url.value) URL.revokeObjectURL(url.value)
  url.value = ''
  stepBytes.value = undefined
}

function showError(message: string, retry = true) {
  loading.value = false
  error.value = message
  canRetry.value = retry
}

function viewerLoadFailed(_error: Error, _retry: () => void, fail: () => void) {
  showError('预览组件加载失败，请重新加载或下载原件。')
  fail()
}

async function loadPreview() {
  clearPreview()
  const format = kind.value
  if (!format) {
    showError('此格式暂不支持在线预览，可下载原件查看。', false)
    return
  }
  if (format === 'solidworks') {
    showError('此 SolidWorks 原件需要转换为 STEP 模型或 PDF 图纸才能在线预览。可下载原件查看。', false)
    return
  }
  const controller = new AbortController()
  request = controller
  loading.value = true
  error.value = ''
  try {
    const file = await readMaterialAttachmentBlob(props.materialId, props.file.id, props.token, controller.signal)
    if (controller.signal.aborted) return
    if (!file.size) {
      showError('附件内容为空，请核对原件。', false)
      return
    }
    if (format === 'step') {
      const bytes = await file.arrayBuffer()
      if (!controller.signal.aborted) stepBytes.value = bytes
      return
    }
    url.value = URL.createObjectURL(file)
    if (format === 'pdf') loading.value = false
  } catch (cause) {
    if (controller.signal.aborted) return
    const denied = cause instanceof PdmApiError && (cause.status === 401 || cause.status === 403)
    showError(denied ? '当前账号无法访问此附件，请核对登录状态和附件权限。' : '附件预览加载失败，请重试或下载查看。', !denied)
  }
}

watch([() => props.token, () => props.materialId, () => props.file.id], loadPreview, { immediate: true })
onBeforeUnmount(clearPreview)
</script>

<template>
  <section class="material-attachment-preview" aria-label="附件预览">
    <header class="material-attachment-preview__header">
      <strong :title="file.originalFileName">{{ file.originalFileName }}</strong>
      <el-button link type="primary" @click="emit('download')">下载原件</el-button>
      <button type="button" class="pdm-icon-button" aria-label="关闭预览" title="关闭预览" @click="emit('close')"><X :size="16" aria-hidden="true" /></button>
    </header>
    <div v-if="kind === 'step' && stepBytes && !error" class="material-attachment-preview__views" aria-label="三维视图">
      <el-button v-for="view in views" :key="view.value" :disabled="loading" @click="stepViewer?.setView(view.value)">{{ view.label }}</el-button>
    </div>
    <div class="material-attachment-preview__viewport">
      <p v-if="loading" class="material-attachment-preview__message" role="status">正在加载附件预览…</p>
      <div v-if="error" class="material-attachment-preview__message" role="alert">
        <p>{{ error }}</p>
        <el-button v-if="canRetry" @click="loadPreview">重新加载</el-button>
      </div>
      <PdfDrawingViewer v-else-if="kind === 'pdf' && url" :url="url" fill-height />
      <StepPreviewViewer v-else-if="kind === 'step' && stepBytes" ref="stepViewer" :buffer="stepBytes" @ready="loading = false" @error="showError($event)" />
      <img v-else-if="url" :src="url" :alt="file.originalFileName" @load="loading = false" @error="showError('图片预览失败，请重试或下载查看。')" />
    </div>
  </section>
</template>

<style scoped>
:global(.el-dialog__body:has(> .material-attachment-preview)) {
  display: flex;
  flex-direction: column;
}
:global(.el-dialog__body:has(> .material-attachment-preview) > :not(.material-attachment-preview)) {
  flex-shrink: 0;
}
.material-attachment-preview {
  display: flex;
  flex: 1 0 0;
  flex-direction: column;
  margin-top: 12px;
  min-width: 0;
  min-height: min(180px, 36dvh);
  border: 1px solid var(--pdm-container-border, var(--pdm-border));
  border-radius: 8px;
  overflow: hidden;
}
.material-attachment-preview__header,.material-attachment-preview__views{display:flex;flex-shrink:0;align-items:center;gap:8px;min-width:0;padding:5px 10px;border-bottom:1px solid var(--pdm-border-soft,var(--pdm-border))}
.material-attachment-preview__header strong{flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:var(--pdm-text)}
.material-attachment-preview__header :is(.el-button,button){flex-shrink:0;margin-left:0}
.material-attachment-preview__views{flex-wrap:wrap}
.material-attachment-preview__views :deep(.el-button){margin-left:0}
.material-attachment-preview__viewport{position:relative;display:flex;flex:1;min-width:0;min-height:0;align-items:stretch;justify-content:center;background:var(--pdm-surface-muted,var(--pdm-surface));overflow:hidden}
.material-attachment-preview__viewport>img{max-width:100%;max-height:100%;width:auto;height:auto;object-fit:contain}
.material-attachment-preview__viewport :deep(.pdf-drawing-viewer){padding:6px 8px 0}
.material-attachment-preview__message{align-self:center;text-align:center;max-width:100%;box-sizing:border-box;margin:0;padding:8px 12px;color:var(--pdm-muted)}
.material-attachment-preview__message[role=status]{z-index:1;border-radius:8px;background:var(--pdm-surface)}
.material-attachment-preview__message p{margin:0 0 6px}
</style>
