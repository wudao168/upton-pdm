<script setup lang="ts">
import { computed, defineAsyncComponent, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { postDesktopMessage, readElectricalApprovalDrawing } from '../api'
import { ElDialog } from 'element-plus'
import { reviewTime, useReleaseReviewProgress, type ReviewContext, type ReviewEntry, type Sheet } from '../releaseReviewProgress'

const PdfDrawingViewer = defineAsyncComponent(() => import('./PdfDrawingViewer.vue'))
const props = defineProps<ReviewContext>()
const emit = defineEmits<{ locateDrawing: [documentId: string] }>()
const root = ref<HTMLElement>()
const pdf = shallowRef<{ key: string; sheet?: Sheet; canvas?: HTMLElement }>()
const { state, error, pause, activeKey, entries, items, drawing: selected, drawingReady, complete, reload, nativeSheet } =
  useReleaseReviewProgress(props, root, pdf)
const diagrams = computed(() => entries.value.filter(e => e.kind === 'drawing' || e.kind === 'pdf'))
const completed = (rows: ReviewEntry[]) => rows.filter(e => e.complete).length
const rowPage = ref(1)
const pageSize = 50
const pages = computed(() => Math.ceil(items.value.length / pageSize))
const rows = computed(() => items.value.slice((rowPage.value - 1) * pageSize, rowPage.value * pageSize))
const pending = computed(() => diagrams.value.find(e => !e.complete))
const expanded = ref(false)
function remaining(entry: ReviewEntry) {
  let missing = 0
  if (entry.pageCount > 1 && state.value) {
    const floor = Math.round(state.value.timing.sheetSeconds * 1000)
    for (let p = 0; p < entry.pageCount; p++) missing += Math.max(0, floor - (entry.pagesMs?.[p] ?? 0))
  }
  return Math.max(missing, entry.requiredMs - entry.elapsedMs) / 1000
}
const seconds = computed(() => selected.value && !selected.value.complete ? remaining(selected.value) : 0)
const timing = computed(() => {
  const value = state.value
  if (!value) return ''
  const total = (value.elapsedMs + value.remainingMs) / 1000
  return '总时长 ' + total + ' 秒 · 剩余 ' + reviewTime(value.remainingMs)
})
const status = computed(() => {
  if (complete.value) return '计时完成'
  if (pause.value) return pause.value
  const kind = entries.value.find(e => e.key === activeKey.value)?.kind
  if (!kind) return '正在核对审核进度…'
  return (kind === 'item' ? '明细' : kind === 'node' ? '节点' : '图纸') + '计时中'
})
const hasPdf = computed(() => diagrams.value.some(d => d.kind === 'pdf'))
function pageHint(entry: ReviewEntry) {
  if (entry.pageCount < 2 || entry.complete || !state.value) return ''
  const required = Math.round(state.value.timing.sheetSeconds * 1000)
  for (let i = 0; i < entry.pageCount; i++) {
    const elapsed = entry.pagesMs?.[i] ?? 0
    if (elapsed < required || (!entry.viewedPages?.[i] && !elapsed)) return '第 ' + (i + 1) + ' 页还需查看'
  }
  return ''
}

function switchSheet(delta: number) {
  if (!nativeSheet.value || !props.drawing) return
  const { documentId, versionId } = props.drawing
  const page = nativeSheet.value.page + delta
  if (page > 0 && page <= nativeSheet.value.pageCount) postDesktopMessage('preview-review-sheet', { documentId, versionId, page })
}

const pdfUrl = ref(''), pdfError = ref('')
const preview = computed(() => entries.value.find(x => x.key === pdf.value?.key))
let sequence = 0
function closePdf() {
  sequence++
  if (pdfUrl.value) URL.revokeObjectURL(pdfUrl.value)
  pdfUrl.value = pdfError.value = ''
  pdf.value = undefined
}
async function openPdf(versionId?: string) {
  const entry = diagrams.value.find(x => x.kind === 'pdf' && x.versionId === versionId)
  if (!entry || !versionId || !props.token) return
  closePdf()
  const request = sequence
  pdf.value = { key: entry.key }
  try {
    const blob = await readElectricalApprovalDrawing(props.taskId, versionId, props.token)
    if (request === sequence) pdfUrl.value = URL.createObjectURL(blob)
  } catch {
    if (request === sequence) pdfError.value = '图纸读取失败，请核对版本和审批资格后重试。'
  }
}
function rendered(sheet: Sheet, canvas: HTMLCanvasElement) {
  if (pdf.value) pdf.value = { key: pdf.value.key, sheet, canvas }
}
function clearRendered(ready: boolean) {
  if (pdf.value && !ready) pdf.value = { key: pdf.value.key }
}
async function locate() {
  const entry = pending.value
  if (!entry) return
  if (entry.kind === 'drawing') return emit('locateDrawing', entry.id)
  if (entry.kind === 'pdf') return openPdf(entry.versionId)
}
watch([() => props.taskId, () => props.token, () => props.assigned, () => props.emergency], () => {
  closePdf()
  rowPage.value = 1
  expanded.value = false
})
onBeforeUnmount(closePdf)
defineExpose({ complete, drawingReady, seconds, openPdf, diagrams })
</script>

<template>
  <section ref="root" class="release-review-progress" aria-label="审核进度">
    <div v-if="error" class="progress-line"><span class="progress-error">{{ error }}</span><button type="button" class="pdm-secondary-action" @click="reload">重试</button></div>
    <span v-else-if="!state">正在核对审核进度…</span>
    <template v-else>
      <div class="progress-line">
        <strong v-if="diagrams.length">图纸 {{ completed(diagrams) }}/{{ diagrams.length }}</strong>
        <strong v-if="items.length">明细 {{ items.length }} 条 × {{ state.timing.itemSeconds }} 秒</strong>
        <span>{{ timing }}</span>
        <strong role="status" :class="{ 'progress-ok': complete || (activeKey && !pause) }">{{ status }}</strong>
        <button v-if="pending && (pending.kind !== 'drawing' || drawing?.ready)" type="button" class="pdm-secondary-action" @click="locate">{{ hasPdf ? '审阅图纸' : '定位未审图纸' }}</button>
        <button v-if="items.length" type="button" class="pdm-secondary-action" :aria-expanded="expanded" @click="expanded = !expanded">{{ expanded ? '收起明细' : '审核明细' }}</button>
      </div>
      <div v-if="selected && nativeSheet && nativeSheet.pageCount > 1" class="progress-line" aria-label="原图翻页">
        <button type="button" class="pdm-secondary-action" :disabled="nativeSheet.page <= 1" @click="switchSheet(-1)">上一页</button>
        <span>第 {{ nativeSheet.page }}/{{ nativeSheet.pageCount }} 页</span>
        <button type="button" class="pdm-secondary-action" :disabled="nativeSheet.page >= nativeSheet.pageCount" @click="switchSheet(1)">下一页</button>
        <span>{{ pageHint(selected) }}</span>
      </div>
      <template v-if="expanded">
        <nav v-if="pages > 1" class="progress-line" aria-label="审核明细分页">
          <button type="button" class="pdm-secondary-action" :disabled="rowPage <= 1" @click="rowPage--">上一页</button>
          <span>第 {{ rowPage }}/{{ pages }} 页 · 共 {{ items.length }} 条</span>
          <button type="button" class="pdm-secondary-action" :disabled="rowPage >= pages" @click="rowPage++">下一页</button>
        </nav>
        <ol :key="rowPage" class="review-rows" tabindex="0" aria-label="本节点送审明细">
          <li v-for="(row, index) in rows" :key="row.id">
            <div><b>{{ (rowPage - 1) * pageSize + index + 1 }}. {{ row.label }}</b> {{ row.detail }}</div>
          </li>
        </ol>
      </template>
    </template>
    <el-dialog v-if="pdf && preview" :model-value="true" :title="preview.label" append-to-body fullscreen destroy-on-close @close="closePdf">
      <div class="review-pdf">
        <strong v-if="error || pdfError" class="progress-error">{{ error || pdfError }}</strong>
        <div v-else class="progress-line"><strong>{{ preview.complete ? '本份图纸已查看' : remaining(preview) ? '本份还需 ' + remaining(preview) + ' 秒' : '请查看全部图页' }}</strong>
          <span>{{ pageHint(preview) }}</span><span>{{ timing }}</span><span v-if="!preview.complete">{{ status }}</span>
          <button v-if="preview.complete && pending?.kind === 'pdf'" type="button" class="pdm-secondary-action" @click="locate">下一份</button>
          <button type="button" class="pdm-secondary-action" @click="closePdf">返回审批</button>
        </div>
        <PdfDrawingViewer v-if="pdfUrl" :key="pdfUrl" :url="pdfUrl" fill-height @ready="clearRendered" @rendered="rendered" />
        <span v-else-if="!pdfError">正在读取冻结图纸…</span>
      </div>
    </el-dialog>
  </section>
</template>

<style scoped>
.release-review-progress,.review-pdf{display:flex;flex-direction:column;gap:6px;min-width:0;font-size:var(--pdm-font-size-body);line-height:1.5;font-variant-numeric:tabular-nums}
.progress-line,.review-rows li{display:flex;gap:6px 10px;align-items:center;flex-wrap:wrap}
.progress-ok{color:var(--pdm-green)}
.progress-error{color:var(--pdm-danger)}
.review-rows{list-style:none;padding:0;margin:0;max-height:32vh;overflow:auto;overscroll-behavior:contain}
.review-rows li{padding:6px;border-bottom:1px solid var(--pdm-container-border,var(--pdm-border))}
.review-rows li div{flex:1;overflow-wrap:anywhere}
.review-pdf{height:calc(100dvh - 118px);min-height:220px}
</style>
