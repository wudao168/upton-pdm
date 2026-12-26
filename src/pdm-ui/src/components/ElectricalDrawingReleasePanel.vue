<script setup lang="ts">
import { computed, ref, useId, watch } from 'vue'
import ReleaseApprovalProgress from './ReleaseApprovalProgress.vue'
import type { ElectricalReviewProgress } from '../types'
import { downloadProjectFile, PdmApiError, requestJson } from '../api'
import { useProjectCenterAccess } from '../projectCenterAccess'
import { userErrorMessage } from '../userErrorMessage'
import type { ElectricalDrawingReleaseFile, PublishedElectricalDrawings } from '../types'

const props = defineProps<{ projectId: string; token: string }>()
const emit = defineEmits<{ viewPublishedDrawings: [drawings: PublishedElectricalDrawings] }>()
const { projectFiles, projectFileDownload } = useProjectCenterAccess()
interface ReleaseRow {
  approvalProgress?: ElectricalReviewProgress[]
  id: string
  number: string
  state: 'Draft' | 'Approval' | 'ProcessReview' | 'Publishing' | 'Published' | 'Rejected' | 'PublishFailed'
  drawingDocumentCount: number
  publishedAt?: string | null
  changeReason?: string | null
  isPublisher: boolean
}
interface Panel {
  canSubmit: boolean
  canReadSource: boolean
  candidates: ElectricalDrawingReleaseFile[]
  packages: ReleaseRow[]
}
const states: Record<ReleaseRow['state'], string> = {
  Draft: '草稿', Approval: '待终审', ProcessReview: '审批中', Publishing: '发布中',
  Published: '已发布', Rejected: '已退回', PublishFailed: '发布失败',
}
const panel = ref<Panel>()
const loading = ref(false)
const saving = ref(false)
const loadError = ref('')
const drawingsError = ref('')
const viewingDrawingsId = ref('')
const downloadingDrawingsId = ref('')
let downloadController: AbortController | undefined
const actionError = ref('')
const drawerOpen = ref(false)
const releaseId = ref('')
const selected = ref<string[]>([])
const note = ref('')
const confirmAction = ref<'delete' | 'withdraw'>()
const reason = ref('')
const createFormId = useId()
const url = () => `/api/projects/${props.projectId}/electrical-drawing-releases`
const canCreate = computed(() => panel.value?.canSubmit && panel.value.canReadSource)
const currentRelease = computed(() => panel.value?.packages.find(row => row.id === releaseId.value))
const ownRelease = computed(() => panel.value?.canSubmit && currentRelease.value?.isPublisher)
const canDownloadDrawings = computed(() => projectFiles.value && projectFileDownload.value)

function readPublishedDrawings(row: ReleaseRow, signal?: AbortSignal) {
  return requestJson<Omit<PublishedElectricalDrawings, 'releaseNumber'>>(`${url()}/${row.id}/drawings`, { cache: 'no-store', signal }, props.token)
}

let generation = 0
let projectGeneration = 0
async function load() {
  const request = ++generation
  loading.value = true
  loadError.value = ''
  try {
    const result = await requestJson<Panel>(url(), { cache: 'no-store' }, props.token)
    if (request === generation) {
      panel.value = result
      const candidates = new Set(result.candidates.map(file => file.versionId))
      selected.value = selected.value.filter(id => candidates.has(id))
    }
  } catch (cause) {
    if (request === generation) loadError.value = userErrorMessage(cause instanceof Error ? cause.message : '电气图纸发布读取失败')
  } finally {
    if (request === generation) loading.value = false
  }
}

function openDrawer(id = '') {
  if (saving.value) return
  releaseId.value = id
  actionError.value = note.value = reason.value = ''
  confirmAction.value = undefined
  selected.value = []
  drawerOpen.value = true
}

function closeDrawer(done: () => void) {
  if (!saving.value) done()
}

async function run<T>(operation: () => Promise<T>, done: (result: T) => void) {
  if (saving.value) return
  const scope = projectGeneration
  saving.value = true
  actionError.value = ''
  try {
    const result = await operation()
    if (scope === projectGeneration) done(result)
  } catch (cause) {
    if (scope === projectGeneration) actionError.value = userErrorMessage(cause instanceof Error ? cause.message : '电气图纸发布操作失败')
  } finally {
    if (scope === projectGeneration) {
      await load()
      if (scope === projectGeneration) saving.value = false
    }
  }
}

function createDraft() {
  if (!canCreate.value || !selected.value.length) return
  void run(() => requestJson<{ id: string }>(url(), {
    method: 'POST', body: JSON.stringify({ versionIds: selected.value, note: note.value }),
  }, props.token), draft => {
    releaseId.value = draft.id
    selected.value = []
    note.value = ''
  })
}

function act(row: ReleaseRow, kind: 'submit' | 'delete' | 'withdraw' | 'retry') {
  void run(() => requestJson(`${url()}/${row.id}/${kind}`, {
    method: 'POST', body: JSON.stringify({ comment: reason.value }),
  }, props.token), () => {
    confirmAction.value = undefined
    reason.value = ''
    if (kind === 'delete') drawerOpen.value = false
  })
}

async function viewDrawings(row: ReleaseRow) {
  if (viewingDrawingsId.value || row.state !== 'Published' || !projectFiles.value) return
  const scope = projectGeneration
  viewingDrawingsId.value = row.id
  drawingsError.value = ''
  try {
    const result = await readPublishedDrawings(row)
    if (scope !== projectGeneration || !projectFiles.value) return
    drawerOpen.value = false
    emit('viewPublishedDrawings', { ...result, releaseNumber: row.number })
  } catch (cause) {
    if (scope === projectGeneration) drawingsError.value = userErrorMessage(cause instanceof Error ? cause.message : '发布图纸定位失败，请重试。')
  } finally {
    if (scope === projectGeneration) viewingDrawingsId.value = ''
  }
}

async function downloadDrawings(row: ReleaseRow) {
  if (downloadingDrawingsId.value || row.state !== 'Published' || !canDownloadDrawings.value) return
  const controller = new AbortController()
  downloadController = controller
  downloadingDrawingsId.value = row.id
  drawingsError.value = ''
  let downloaded = 0
  try {
    const result = await readPublishedDrawings(row, controller.signal)
    if (controller.signal.aborted || !canDownloadDrawings.value) return
    if (result.projectId !== props.projectId || !result.files.length || result.files.some(file => !file.currentVersion?.id)) {
      throw new Error('本次发布的图纸版本不完整，请刷新后重试。')
    }
    for (const file of result.files) {
      if (controller.signal.aborted || !canDownloadDrawings.value) return
      await downloadProjectFile(result.projectId, file, props.token, file.currentVersion?.id, false, controller.signal)
      downloaded++
    }
  } catch (cause) {
    if (controller.signal.aborted) return
    const detail = cause instanceof PdmApiError && cause.status === 403
      ? '当前账号没有该发布目录的下载权限。'
      : userErrorMessage(cause instanceof Error ? cause.message : '发布图纸下载失败，请重试。')
    drawingsError.value = downloaded ? `已提交 ${downloaded} 份下载。${detail}` : detail
  } finally {
    if (downloadController === controller) {
      downloadController = undefined
      downloadingDrawingsId.value = ''
    }
  }
}

watch(() => [props.projectId, props.token], (_, __, onCleanup) => {
  panel.value = undefined
  saving.value = drawerOpen.value = false
  confirmAction.value = undefined
  note.value = reason.value = actionError.value = releaseId.value = ''
  viewingDrawingsId.value = downloadingDrawingsId.value = drawingsError.value = ''
  selected.value = []
  void load()
  onCleanup(() => { generation++; projectGeneration++; downloadController?.abort() })
}, { immediate: true })
</script>

<template>
  <section class="pdm-panel drawing-release-panel" aria-label="电气图纸发布" :aria-busy="loading || saving">
    <header class="drawing-release-heading">
      <div class="pdm-release-heading-text"><h3>电气图纸发布</h3></div>
      <button type="button" class="pdm-secondary-action" :disabled="loading || saving" @click="load">刷新</button>
      <button v-if="canCreate" type="button" class="pdm-primary-action" data-pdm-primary
        :disabled="drawerOpen" @click="openDrawer()">新建发布</button>
    </header>
    <div class="drawing-release-results">
      <p v-if="loadError" role="alert">{{ loadError }}</p>
      <p v-else-if="!panel?.packages.length">{{ loading ? '正在读取发布记录…' : '暂无电气图纸发布记录。' }}</p>
      <p v-if="drawingsError && !drawerOpen" role="alert">{{ drawingsError }}</p>
      <div v-for="row in panel?.packages" :key="row.id" class="drawing-release-entry">
        <button type="button" class="drawing-release-row pdm-release-package-row" @click="openDrawer(row.id)">
          <span><strong>{{ row.number }}</strong><small>{{ row.drawingDocumentCount }} 份<template v-if="row.publishedAt"> · {{ row.publishedAt.slice(0, 10) }}</template></small></span>
          <em :class="{ 'is-published': row.state === 'Published', 'is-failed': row.state === 'PublishFailed' }">{{ states[row.state] }}</em>
        </button>
        <button v-if="row.state === 'Published' && canDownloadDrawings" type="button" class="pdm-primary-action" data-pdm-primary
          :disabled="!!downloadingDrawingsId" @click="downloadDrawings(row)">{{ downloadingDrawingsId === row.id ? '正在下载…' : '下载' }}</button>
        <ReleaseApprovalProgress v-if="row.approvalProgress?.length && ['Approval','ProcessReview'].includes(row.state)"
          :steps="row.approvalProgress" :state="states[row.state]" compact />
      </div>
    </div>
  </section>

  <el-drawer v-model="drawerOpen" class="pdm-bom-release-drawer drawing-release-drawer" title="电气图纸审批发布"
    direction="rtl" size="min(1680px, calc(100vw - 24px))" :before-close="closeDrawer"
    :close-on-click-modal="!saving" :close-on-press-escape="!saving" destroy-on-close>
    <template #footer>
      <button v-if="!releaseId && canCreate" :form="createFormId" type="submit" class="pdm-primary-action"
        :disabled="saving || loading || !selected.length">创建草稿</button>
      <button v-else-if="currentRelease && ownRelease && ['Draft', 'Rejected'].includes(currentRelease.state) && !confirmAction"
        type="button" class="pdm-primary-action" data-pdm-primary :disabled="saving" @click="act(currentRelease, 'submit')">自审并提交</button>
      <button v-else-if="currentRelease?.state === 'PublishFailed' && ownRelease"
        type="button" class="pdm-primary-action" :disabled="saving" @click="act(currentRelease, 'retry')">重试发布</button>
    </template>
    <div class="pdm-bom-release-workspace">
      <aside class="pdm-bom-release-history pdm-bom-release-pane drawing-release-results" aria-label="发布包记录">
        <strong>发布记录</strong>
        <div v-if="releaseId && canCreate" class="drawing-new-release">
          <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="saving" @click="openDrawer()">新建发布</button>
        </div>
        <p v-if="!panel?.packages.length">暂无电气图纸发布记录。</p>
        <button v-for="row in panel?.packages" :key="row.id" type="button" class="drawing-release-row"
          :class="{ 'is-active': row.id === releaseId }" :aria-pressed="row.id === releaseId" :disabled="saving" @click="openDrawer(row.id)">
          <span><strong>{{ row.number }}</strong><small>{{ row.drawingDocumentCount }} 份</small></span>
          <em :class="{ 'is-published': row.state === 'Published', 'is-failed': row.state === 'PublishFailed' }">{{ states[row.state] }}</em>
        </button>
      </aside>
      <div class="release-center">
        <p v-if="actionError || drawingsError || loadError" class="drawing-release-error" role="alert">{{ actionError || drawingsError || loadError }}</p>
        <form v-if="!releaseId && canCreate" :id="createFormId" class="pdm-release-create-form" @submit.prevent="createDraft">
          <section class="pdm-release-create-header pdm-bom-release-pane" aria-label="发布参数">
            <label class="drawing-release-label">发布备注<textarea v-model.trim="note" rows="3" maxlength="500" :disabled="saving" /></label>
          </section>
          <section class="release-detail-picker pdm-bom-release-pane drawing-release-files" aria-label="选择主项目电气图纸">
            <strong>选择主项目电气图纸（PDF，已选 {{ selected.length }} 份）</strong>
            <p v-if="!panel?.candidates.length">电气图纸目录暂无可发布的 PDF。</p>
            <div v-else class="pdm-table-scroll">
              <table class="pdm-edit-table">
                <colgroup><col class="drawing-release-narrow-column"><col><col class="drawing-release-narrow-column"></colgroup>
                <thead><tr><th>选择</th><th>文件名称</th><th>版本</th></tr></thead>
                <tbody><tr v-for="file in panel.candidates" :key="file.versionId">
                  <td><input v-model="selected" type="checkbox" :value="file.versionId" :aria-label="`选择 ${file.fileName}`" :disabled="saving"></td>
                  <td class="drawing-release-filename">{{ file.fileName }}</td><td>V{{ file.versionNumber }}</td>
                </tr></tbody>
              </table>
            </div>
          </section>
        </form>
        <section v-else-if="currentRelease" class="pdm-bom-release-pane drawing-result-detail" aria-label="发布详情">
          <h3>{{ currentRelease.number }}</h3>
          <ReleaseApprovalProgress v-if="currentRelease.approvalProgress?.length" :steps="currentRelease.approvalProgress" :state="states[currentRelease.state]" />
          <p>{{ states[currentRelease.state] }} · {{ currentRelease.drawingDocumentCount }} 份图纸<template v-if="currentRelease.publishedAt"> · {{ currentRelease.publishedAt.slice(0, 10) }}</template></p>
          <p v-if="currentRelease.changeReason">备注 {{ currentRelease.changeReason }}</p>
          <div v-if="currentRelease.state === 'Published' && projectFiles" class="drawing-result-actions">
            <button type="button" class="pdm-secondary-action" :disabled="!!viewingDrawingsId"
              @click="viewDrawings(currentRelease)">{{ viewingDrawingsId ? '正在定位…' : '查看图纸' }}</button>
          </div>
          <div v-if="confirmAction && ownRelease" class="drawing-result-detail">
            <strong>{{ confirmAction === 'withdraw' ? '确认撤回发布' : '确认删除草稿' }}</strong>
            <label v-if="confirmAction === 'withdraw'" class="drawing-release-label">撤回原因<input v-model.trim="reason" maxlength="500" :disabled="saving"></label>
            <div class="drawing-result-actions">
              <button type="button" class="pdm-secondary-action" :disabled="saving" @click="confirmAction = undefined; reason = ''">取消</button>
              <button type="button" class="pdm-danger-action" :disabled="saving || confirmAction === 'withdraw' && !reason"
                @click="act(currentRelease, confirmAction)">确认</button>
            </div>
          </div>
          <div v-else-if="ownRelease" class="drawing-result-actions">
            <button v-if="currentRelease.state === 'Draft'" type="button" class="pdm-secondary-action" :disabled="saving" @click="confirmAction = 'delete'">删除草稿</button>
            <button v-if="['Approval', 'Rejected'].includes(currentRelease.state)" type="button" class="pdm-danger-action"
              :disabled="saving" @click="confirmAction = 'withdraw'">撤回</button>
          </div>
        </section>
        <p v-else-if="loading || saving" role="status">正在读取发布记录…</p>
      </div>
    </div>
  </el-drawer>
</template>

<style scoped>
.drawing-release-panel { padding: 0; min-width: 0; min-height: 0; overflow: auto; }
.drawing-release-heading { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; min-height: 60px; padding: 8px 12px; border-bottom: 1px solid var(--pdm-border); background: var(--pdm-surface); position: sticky; top: 0; z-index: 1; }
.drawing-release-heading > .pdm-release-heading-text { flex: 1 1 auto; }
.drawing-result-detail > h3 { margin: 0; font-size: var(--pdm-font-size-heading); }
.drawing-release-results { display: flex; flex-direction: column; gap: 6px; padding: 10px 12px; overflow: auto; }
.drawing-release-results p, .drawing-release-files p { margin: 0; color: var(--pdm-muted); }
.drawing-release-error, .drawing-release-results p[role="alert"] { margin: 0 0 8px; color: var(--pdm-danger); }
.drawing-release-label { display: grid; gap: 4px; }
.drawing-release-entry > .release-flow { flex: 1 0 100%; }
.drawing-release-entry { display: flex; flex-wrap: wrap; align-items: center; gap: var(--pdm-control-gap, 8px); }
.drawing-release-entry > .pdm-release-package-row { flex: 1 1 0; }
.drawing-release-files { display: flex; flex-direction: column; min-width: 0; min-height: 0; gap: 8px; }
.drawing-release-files table { width: 100%; table-layout: fixed; }
.drawing-release-files .drawing-release-narrow-column { width: 72px !important; }
.drawing-release-files td.drawing-release-filename { text-align: left; overflow-wrap: anywhere; }
.drawing-release-row { display: flex; align-items: center; justify-content: space-between; gap: 8px; width: 100%; min-width: 0; padding: 6px 8px; border: 0; border-radius: 6px; background: transparent; color: var(--pdm-text); text-align: left; }
.drawing-release-row:hover, .drawing-release-row.is-active { background: var(--pdm-theme-accent-soft); }
.drawing-release-row:focus-visible { outline: 2px solid var(--pdm-theme-accent); outline-offset: -2px; }
.drawing-release-row small { display: block; color: var(--pdm-muted); }
.drawing-release-row strong, .drawing-result-detail { overflow-wrap: anywhere; }
.drawing-release-row em { flex: 0 0 auto; padding: 2px 6px; border-radius: 999px; background: var(--pdm-surface-soft); color: var(--pdm-muted); font-style: normal; }
.drawing-release-row em.is-published { background: var(--pdm-green-soft); color: var(--pdm-green); }
.drawing-release-row em.is-failed { background: var(--pdm-danger-soft); color: var(--pdm-danger); }
.drawing-new-release { align-self: flex-start; }
.drawing-result-detail { display: grid; align-content: start; gap: 8px; min-height: 0; overflow: auto; }
.drawing-result-detail p { margin: 0; }
.drawing-result-actions { display: flex; flex-wrap: wrap; gap: 6px; }
</style>
