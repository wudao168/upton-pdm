<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import ReleaseApprovalProgress from './ReleaseApprovalProgress.vue'
import ElectricalApprovalTask from './ElectricalApprovalTask.vue'
import ElectricalDrawingReleaseLayout from './ElectricalDrawingReleaseLayout.vue'
import ReleasePackageHistory from './ReleasePackageHistory.vue'
import { downloadProjectFile, PdmApiError, requestJson } from '../api'
import { useProjectCenterAccess } from '../projectCenterAccess'
import { userErrorMessage } from '../userErrorMessage'
import type { ElectricalDrawingReleaseFile, PublishedElectricalDrawings, ElectricalReviewProgress, MyApprovalTask } from '../types'

const props = defineProps<{
  projectId: string
  token: string
  embedded?: boolean
  initialReleaseId?: string
  approvalTasks?: readonly MyApprovalTask[]
}>()
const emit = defineEmits<{
  viewPublishedDrawings: [drawings: PublishedElectricalDrawings]
  open: [releaseId: string]
  saving: [saving: boolean]
  changed: []
  done: [message?: string]
}>()
const { projectFiles, projectFileDownload } = useProjectCenterAccess()
interface ReleaseRow {
  approvalProgress?: ElectricalReviewProgress[]
  id: string
  number: string
  state: 'Draft' | 'Approval' | 'ProcessReview' | 'Publishing' | 'Published' | 'Rejected' | 'PublishFailed'
  drawingDocumentCount: number
  createdAt?: string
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
const loadingArchive = ref(false)
const downloadingDrawingsId = ref('')
let downloadController: AbortController | undefined
const actionError = ref('')
const taskSaving = ref(false)
const releaseId = ref('')
const selected = ref<string[]>([])
const note = ref('')
const confirmAction = ref<'delete' | 'withdraw'>()
const reason = ref('')
const url = () => `/api/projects/${props.projectId}/electrical-drawing-releases`
const canCreate = computed(() => panel.value?.canSubmit && panel.value.canReadSource)
const currentRelease = computed(() => panel.value?.packages.find(row => row.id === releaseId.value))
const history = computed(() => (panel.value?.packages ?? []).map(row => ({
  id: row.id, number: row.number, state: states[row.state], description: `${row.drawingDocumentCount} 份图纸`,
})))
const ownRelease = computed(() => panel.value?.canSubmit && currentRelease.value?.isPublisher)
const canDownloadDrawings = computed(() => projectFiles.value && projectFileDownload.value)

const knownDraftFiles = ref<Record<string, string[]>>({})
const resolvedTask = ref('')
const archive = ref<PublishedElectricalDrawings>()
const busy = computed(() => saving.value || !!downloadingDrawingsId.value || taskSaving.value)
const canSelect = computed(() => !busy.value && !loading.value)
const activeTask = computed(() => {
  const row = currentRelease.value
  if (!row || !['Approval', 'ProcessReview'].includes(row.state)) return
  return props.approvalTasks?.find(task => task.electricalApproval && task.electricalDrawingApproval && task.canDecide !== false
    && task.id !== resolvedTask.value && task.projectId === props.projectId && task.releasePackageId === row.id
    && (!task.releasePackageNumber || task.releasePackageNumber === row.number))
})
const displayFiles = computed(() => {
  const row = currentRelease.value
  if (!row) return !releaseId.value && canCreate.value ? panel.value?.candidates : []
  if (row.state === 'Published') {
    return archive.value?.files.map(file => ({
      versionId: file.currentVersion!.id, versionNumber: file.currentVersion!.versionNumber, fileName: file.fileName,
    }))
  }
  const ids = knownDraftFiles.value[row.id]
  if (!ids || !row.isPublisher || !panel.value?.canReadSource || ids.length !== row.drawingDocumentCount) return []
  const candidates = new Map(panel.value.candidates.map(file => [file.versionId, file]))
  const files = ids.map(id => candidates.get(id)).filter((file): file is ElectricalDrawingReleaseFile => !!file)
  return files.length === ids.length ? files : []
})
const layoutProps = computed(() => {
  const row = currentRelease.value
  return {
    number: row?.number, status: row ? states[row.state] : !releaseId.value && canCreate.value ? '新建' : '',
    createdAt: row?.createdAt, publishedAt: row?.publishedAt, progress: row?.approvalProgress,
    files: displayFiles.value, count: row?.drawingDocumentCount, note: row?.changeReason,
    create: !releaseId.value && !!canCreate.value, pending: busy.value, loading: loading.value || loadingArchive.value,
    error: actionError.value || drawingsError.value || loadError.value,
  }
})

async function readPublishedDrawings(row: ReleaseRow, signal?: AbortSignal): Promise<PublishedElectricalDrawings> {
  const result = await requestJson<Omit<PublishedElectricalDrawings, 'releaseNumber'>>(`${url()}/${row.id}/drawings`, { cache: 'no-store', signal }, props.token)
  if (result.projectId !== props.projectId || !result.files.length || result.files.length !== row.drawingDocumentCount
      || result.files.some(file => !file.currentVersion?.id)) {
    throw new Error('本次发布的图纸版本不完整，请刷新后重试。')
  }
  return { ...result, releaseNumber: row.number }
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
      if (releaseId.value === 'latest') releaseId.value = result.packages[0]?.id ?? ''
      if (releaseId.value && !currentRelease.value) loadError.value = '该发布单不存在或已无查看权限，请重新选择。'
    }
  } catch (cause) {
    if (request === generation) {
      panel.value = undefined
      loadError.value = userErrorMessage(cause instanceof Error ? cause.message : '电气图纸发布读取失败')
    }
  } finally {
    if (request === generation) loading.value = false
  }
}

function selectRelease(id: string) {
  if (!canSelect.value || id === releaseId.value) return
  releaseId.value = id
  actionError.value = note.value = reason.value = drawingsError.value = loadError.value = ''
  confirmAction.value = undefined
  selected.value = []
}

function finishTask(message?: string) {
  resolvedTask.value = activeTask.value?.id ?? ''
  taskSaving.value = false
  emit('changed')
  emit('done', message)
  void load()
}

async function run<T>(operation: () => Promise<T>, done: (result: T) => void) {
  if (!canSelect.value) return
  const scope = projectGeneration
  saving.value = true
  actionError.value = ''
  try {
    const result = await operation()
    if (scope === projectGeneration) {
      done(result)
      emit('changed')
    }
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
  if (!canCreate.value || releaseId.value || !selected.value.length) return
  const versionIds = [...selected.value]
  void run(() => requestJson<{ id: string }>(url(), {
    method: 'POST', body: JSON.stringify({ versionIds, note: note.value }),
  }, props.token), draft => {
    knownDraftFiles.value[draft.id] = versionIds
    releaseId.value = draft.id
    selected.value = []
    note.value = ''
  })
}

function act(row: ReleaseRow, kind: 'submit' | 'delete' | 'withdraw' | 'retry') {
  if (!ownRelease.value || row.id !== releaseId.value || kind === 'withdraw' && !reason.value) return
  void run(() => requestJson(`${url()}/${row.id}/${kind}`, {
    method: 'POST', body: JSON.stringify({ comment: reason.value }),
  }, props.token), () => {
    confirmAction.value = undefined
    reason.value = ''
    if (kind === 'delete') {
      delete knownDraftFiles.value[row.id]
      releaseId.value = 'latest'
    }
  })
}

function viewDrawings(row: ReleaseRow) {
  if (row.id !== releaseId.value || row.state !== 'Published' || !projectFiles.value || !archive.value) return
  emit('viewPublishedDrawings', archive.value)
}

async function downloadDrawings(row: ReleaseRow) {
  if (downloadingDrawingsId.value || row.state !== 'Published' || !canDownloadDrawings.value) return
  const controller = new AbortController()
  downloadController = controller
  downloadingDrawingsId.value = row.id
  drawingsError.value = ''
  let downloaded = 0
  try {
    const result = props.embedded && archive.value && releaseId.value === row.id ? archive.value : await readPublishedDrawings(row, controller.signal)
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

watch([currentRelease, projectFiles], async ([row, allowed], _, onCleanup) => {
  archive.value = undefined
  loadingArchive.value = false
  drawingsError.value = ''
  if (!props.embedded || !allowed || row?.state !== 'Published') return
  const controller = new AbortController()
  onCleanup(() => controller.abort())
  loadingArchive.value = true
  try {
    const result = await readPublishedDrawings(row, controller.signal)
    if (!controller.signal.aborted) archive.value = result
  } catch (cause) {
    if (!controller.signal.aborted) drawingsError.value = userErrorMessage(cause instanceof Error ? cause.message : '发布图纸读取失败，请重试。')
  } finally {
    if (!controller.signal.aborted) loadingArchive.value = false
  }
})
watch(busy, value => { if (props.embedded) emit('saving', value) }, { flush: 'sync' })
watch(() => props.initialReleaseId, id => {
  if (!props.embedded || !canSelect.value) return
  selectRelease(id === 'latest' ? panel.value?.packages[0]?.id ?? '' : id ?? '')
})
watch(() => [props.projectId, props.token], (_, __, onCleanup) => {
  panel.value = undefined
  saving.value = taskSaving.value = false
  confirmAction.value = undefined
  note.value = reason.value = actionError.value = resolvedTask.value = ''
  releaseId.value = props.initialReleaseId ?? ''
  downloadingDrawingsId.value = drawingsError.value = ''
  selected.value = []
  knownDraftFiles.value = {}
  void load()
  onCleanup(() => { generation++; projectGeneration++; downloadController?.abort() })
}, { immediate: true })
</script>

<template>
  <section v-if="!embedded" class="pdm-panel drawing-release-panel" aria-label="电气图纸发布" :aria-busy="loading || saving">
    <header class="drawing-release-heading">
      <div class="pdm-release-heading-text"><h3>电气图纸发布</h3></div>
      <button type="button" class="pdm-secondary-action" :disabled="loading || saving" @click="load">刷新</button>
      <button v-if="canCreate" type="button" class="pdm-primary-action" data-pdm-primary
        :disabled="!canSelect" @click="emit('open', '')">新建发布</button>
    </header>
    <div class="drawing-release-results">
      <p v-if="loadError" role="alert">{{ loadError }}</p>
      <p v-else-if="!panel?.packages.length">{{ loading ? '正在读取发布记录…' : '暂无电气图纸发布记录。' }}</p>
      <p v-if="drawingsError" role="alert">{{ drawingsError }}</p>
      <div v-for="row in panel?.packages" :key="row.id" class="drawing-release-entry">
        <button type="button" class="drawing-release-row pdm-release-package-row" :disabled="!canSelect" @click="emit('open', row.id)">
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

  <component v-else :is="activeTask ? ElectricalApprovalTask : ElectricalDrawingReleaseLayout" :key="activeTask?.id || 'release'"
    v-bind="activeTask ? { task: activeTask, token, embedded } : layoutProps"
    v-model:selected="selected" v-model:draft-note="note"
    @saving="taskSaving = $event" @done="finishTask" @invalid="finishTask('该审批已处理或不再分配给你。')" @create="createDraft">
    <template #actions>
      <template v-if="!activeTask">
        <button v-if="!confirmAction" type="button" class="pdm-secondary-action" :disabled="!canSelect" @click="load">刷新</button>
        <template v-if="currentRelease && ownRelease">
          <template v-if="confirmAction">
            <label v-if="confirmAction === 'withdraw'" class="drawing-withdraw">撤回原因<input v-model.trim="reason" maxlength="500" :disabled="busy"></label>
            <strong v-else>确认删除此草稿？</strong>
            <button type="button" class="pdm-secondary-action" :disabled="busy" @click="confirmAction = undefined; reason = ''">取消</button>
            <button type="button" class="pdm-danger-action" :disabled="!canSelect || confirmAction === 'withdraw' && !reason"
              @click="act(currentRelease, confirmAction)">确认</button>
          </template>
          <template v-else>
            <button v-if="currentRelease.state === 'Draft'" type="button" class="pdm-danger-action"
              :disabled="!canSelect" @click="confirmAction = 'delete'">删除草稿</button>
            <button v-if="['Approval', 'Rejected'].includes(currentRelease.state)" type="button" class="pdm-danger-action"
              :disabled="!canSelect" @click="confirmAction = 'withdraw'">撤回</button>
            <button v-if="['Draft', 'Rejected'].includes(currentRelease.state)" type="button" class="pdm-primary-action" data-pdm-primary
              :disabled="!canSelect" @click="act(currentRelease, 'submit')">自审并提交</button>
            <button v-if="currentRelease.state === 'PublishFailed'" type="button" class="pdm-primary-action"
              :disabled="!canSelect" @click="act(currentRelease, 'retry')">重试发布</button>
          </template>
        </template>
        <template v-if="currentRelease?.state === 'Published' && projectFiles">
          <button type="button" class="pdm-secondary-action" :disabled="!canSelect || !archive"
            @click="viewDrawings(currentRelease)">查看图纸</button>
          <button v-if="canDownloadDrawings" type="button" class="pdm-primary-action" data-pdm-primary
            :disabled="!canSelect || !archive" @click="downloadDrawings(currentRelease)">{{ downloadingDrawingsId ? '正在下载…' : '下载图纸' }}</button>
        </template>
      </template>
    </template>
    <template #history>
      <ReleasePackageHistory :records="history" :outside="false" :can-create="!!canCreate"
        :selected="releaseId" :busy="!canSelect" @select="selectRelease" />
    </template>
    <template #empty><p class="pdm-muted">暂无可查看的电气图纸发布记录。</p></template>
  </component>
</template>

<style scoped>
.drawing-release-panel { padding: 0; min-width: 0; min-height: 0; overflow: auto; }
.drawing-release-heading { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; min-height: 60px; padding: 8px 12px; border-bottom: 1px solid var(--pdm-border); background: var(--pdm-surface); position: sticky; top: 0; z-index: 1; }
.drawing-release-heading > .pdm-release-heading-text { flex: 1 1 auto; }
.drawing-release-results { display: flex; flex-direction: column; gap: 6px; padding: 10px 12px; overflow: auto; }
.drawing-release-results p { margin: 0; color: var(--pdm-muted); }
.drawing-release-results p[role="alert"] { margin: 0 0 8px; color: var(--pdm-danger); }
.drawing-release-entry > .release-flow { flex: 1 0 100%; }
.drawing-release-entry { display: flex; flex-wrap: wrap; align-items: center; gap: var(--pdm-control-gap, 8px); }
.drawing-release-entry > .pdm-release-package-row { flex: 1 1 0; }
.drawing-release-row { display: flex; align-items: center; justify-content: space-between; gap: 8px; width: 100%; min-width: 0; padding: 6px 8px; border: 0; border-radius: 6px; background: transparent; color: var(--pdm-text); text-align: left; }
.drawing-release-row:hover, .drawing-release-row.is-active { background: var(--pdm-theme-accent-soft); }
.drawing-release-row:focus-visible { outline: 2px solid var(--pdm-theme-accent); outline-offset: -2px; }
.drawing-release-row small { display: block; color: var(--pdm-muted); }
.drawing-release-row strong { overflow-wrap: anywhere; }
.drawing-release-row em { flex: 0 0 auto; padding: 2px 6px; border-radius: 999px; background: var(--pdm-surface-soft); color: var(--pdm-muted); font-style: normal; }
.drawing-release-row em.is-published { background: var(--pdm-green-soft); color: var(--pdm-green); }
.drawing-release-row em.is-failed { background: var(--pdm-danger-soft); color: var(--pdm-danger); }
.drawing-withdraw { display: flex; align-items: center; gap: 6px; white-space: nowrap; }
.drawing-withdraw input { border-radius: 999px; border: 1px solid var(--pdm-container-border, var(--pdm-border)); height: 28px; padding-inline: 10px; }
</style>
