<script setup lang="ts">
import { computed, h, nextTick, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { ChevronLeft, ChevronRight, Film, Image as ImageIcon, Maximize2, Play, RotateCcw, RotateCw, Trash2, X, ZoomIn, ZoomOut } from '@lucide/vue'
import { ElMessageBox } from 'element-plus'
import { Pin, PinOff } from '@lucide/vue'
import { batchProjectGallery, deleteProjectFile, listProjectFiles, listProjectGallery, PdmApiError, ProjectFileUploadReceiptUnknownError,
  projectGalleryMediaUrl, renameProjectFile, uploadProjectFile } from '../api'
import { createClientUuid } from '../clientId'
import { fileWithDateSuffix, normalizedFileName, projectFileExtension } from '../projectFileNames'
import ProjectGalleryInlineName from './ProjectGalleryInlineName.vue'
import { ElMessage } from '../statusMessage'
import { userErrorMessage } from '../userErrorMessage'
import type { ProjectGalleryBatchAction, ProjectGalleryItem, ProjectGalleryMediaKind, ProjectGalleryPage, ProjectGallerySelection } from '../types'

const props = withDefaults(defineProps<{
  projectId: string
  token?: string
  active?: boolean
  canOpenFolder?: boolean
}>(), { active: true, canOpenFolder: false })
const emit = defineEmits<{ 'open-folder': [folderId: string] }>()

const filters = [
  { value: 'all', text: '全部' },
  { value: 'image', text: '图片' },
  { value: 'video', text: '视频' },
] as const
type Filter = typeof filters[number]['value']
type Preview = { page: ProjectGalleryPage; index: number }
type InlinePlayback = { key: string; state: 'waiting' | 'open' | 'failed' }
type UploadFailure = { file: File; reason: string; retryable: boolean }
type AllMatchingSelection = { kind?: ProjectGalleryMediaKind; asOf: string; total: number; excluded: Set<string> }

const batchActions = [
  { value: 'pin', text: '批量置顶' },
  { value: 'unpin', text: '批量取消置顶' },
  { value: 'recycle', text: '批量移入回收站' },
] as const

const pageSize = 24
const filter = ref<Filter>('all')
const pageNumber = ref(1)
const gallery = shallowRef<ProjectGalleryPage>()
const thumbnailsUnavailable = ref(new Set<string>())
const videoDurations = ref(new Map<string, number>())
const loading = ref(false)
const loadError = ref('')
const scroller = ref<HTMLElement>()
const inlinePlayback = shallowRef<InlinePlayback>()
const inlinePlaying = ref(false)
let listRequest: AbortController | undefined
let mediaExpiresAt = Infinity
const filePicker = ref<HTMLInputElement>()
const uploadProgress = ref<{ name: string; index: number; total: number; percent: number }>()
const uploadFailures = shallowRef<UploadFailure[]>([])
const cancelingUpload = ref(false)
const editingFileId = ref('')
const checked = shallowRef(new Map<string, ProjectGalleryItem>())
const allMatching = shallowRef<AllMatchingSelection>()
const batchAction = ref<ProjectGalleryBatchAction>()
const batchNotice = ref('')
let batchRequest: AbortController | undefined
let pendingOperation: { key: string; id: string } | undefined
let uploadRequest: AbortController | undefined
let cancelEditDialog: (() => void) | undefined
let writeScope = 0

const dialog = ref<HTMLDialogElement>()
const closeButton = ref<HTMLButtonElement>()
const previewViewport = ref<HTMLElement>()
const preview = shallowRef<Preview>()
const previewLoading = ref(false)
const previewError = ref('')
const mediaState = ref<'loading' | 'ready' | 'failed'>('loading')
const mediaRevision = ref(0)
const zoom = ref(1)
const rotation = ref(0)
let previewRequest: AbortController | undefined
let returnFocus: HTMLElement | undefined
let returnScroll = 0

const selected = computed(() => preview.value?.page.items[preview.value.index])
const selectedPosition = computed(() => preview.value ? (preview.value.page.page - 1) * preview.value.page.pageSize + preview.value.index : 0)
const totalPages = computed(() => Math.max(1, Math.ceil((gallery.value?.total ?? 0) / (gallery.value?.pageSize ?? pageSize))))
const previewUrl = computed(() => selected.value ? projectGalleryMediaUrl(props.projectId, selected.value) : '')
const allowedExtensions = computed(() => gallery.value?.acceptedUploadExtensions ?? [])
const canUpload = computed(() => Boolean(props.token && gallery.value?.folderId && gallery.value.canUpload && allowedExtensions.value.length))
const writing = computed(() => Boolean(editingFileId.value || uploadProgress.value || batchAction.value))
const canSelect = computed(() => Boolean(gallery.value?.canPin || gallery.value?.canBatchRecycle || gallery.value?.items.some(isSelectable)))
const canSelectAll = computed(() => Boolean(gallery.value?.total && gallery.value.selectionAsOf && canSelect.value))
const selectionCount = computed(() => allMatching.value ? Math.max(0, allMatching.value.total - allMatching.value.excluded.size) : checked.value.size)
const showSelectionActions = computed(() => Boolean((canSelect.value && gallery.value?.total) || (loading.value && selectionCount.value)))
const availableActions = computed(() => {
  if (!selectionCount.value) return []
  if (allMatching.value) return batchActions.filter(action => action.value === 'recycle' ? gallery.value?.canBatchRecycle : gallery.value?.canPin)
  return batchActions.filter(action => Array.from(checked.value.values()).some(item => supportsAction(item, action.value)))
})
const retryableUploads = computed(() => uploadFailures.value.filter(item => item.retryable))
const mediaKind = (): ProjectGalleryMediaKind | undefined => filter.value === 'all' ? undefined : filter.value
const itemKey = (item: ProjectGalleryItem) => `${item.id}:${item.versionId}`
const thumbnailUrl = (item: ProjectGalleryItem) => projectGalleryMediaUrl(props.projectId, item, true)

function videoDuration(item: ProjectGalleryItem) {
  const duration = videoDurations.value.get(itemKey(item))
  if (duration === undefined) return undefined
  const total = Math.floor(duration)
  const seconds = String(total % 60).padStart(2, '0')
  const minutes = Math.floor(total / 60)
  return minutes < 60 ? `${minutes}:${seconds}` : `${Math.floor(minutes / 60)}:${String(minutes % 60).padStart(2, '0')}:${seconds}`
}

function rememberVideoDuration(item: ProjectGalleryItem, event: Event) {
  const duration = (event.currentTarget as HTMLVideoElement).duration
  if (Number.isFinite(duration) && duration > 0) videoDurations.value.set(itemKey(item), duration)
}

function recordMediaExpiry(page: ProjectGalleryPage) {
  const timestamp = Date.parse(page.mediaExpiresAt ?? '')
  mediaExpiresAt = Number.isFinite(timestamp) ? timestamp : Infinity
}

function requestMessage(error: unknown) {
  if (error instanceof PdmApiError && error.status === 401) return '登录已过期，请重新登录。'
  if (error instanceof PdmApiError && error.status === 403) return '当前账号没有此项目图库的查看权限。'
  if (error instanceof PdmApiError && error.status === 0) return userErrorMessage(error.message)
  return '项目图库暂时无法读取，请重试。'
}

async function loadPage(keepPageVisible = false, retryThumbnails = false) {
  listRequest?.abort()
  if (!keepPageVisible) {
    stopInlinePlayback()
    gallery.value = undefined
    thumbnailsUnavailable.value.clear()
  }
  loadError.value = ''
  if (!props.active || !props.token || !props.projectId) return
  const request = new AbortController()
  const { projectId, token } = props
  const kind = mediaKind()
  listRequest = request
  loading.value = true
  try {
    let result = await listProjectGallery(projectId, pageNumber.value, pageSize, kind, token, request.signal)
    if (request.signal.aborted) return
    const lastPage = Math.max(1, Math.ceil(result.total / result.pageSize))
    if (result.page > lastPage) result = await listProjectGallery(projectId, lastPage, pageSize, kind, token, request.signal)
    if (request.signal.aborted) return
    recordMediaExpiry(result)
    if (retryThumbnails) thumbnailsUnavailable.value.clear()
    gallery.value = result
    pageNumber.value = result.page
    if (!canSelect.value && (checked.value.size || allMatching.value)) {
      clearSelection()
    } else if (checked.value.size) {
      const updated = new Map(checked.value)
      for (const item of result.items) {
        if (!updated.has(item.id)) continue
        if (isSelectable(item)) updated.set(item.id, item)
        else updated.delete(item.id)
      }
      checked.value = updated
    }
  } catch (error) {
    if (!request.signal.aborted) {
      gallery.value = undefined
      loadError.value = requestMessage(error)
    }
  } finally {
    if (listRequest === request) {
      listRequest = undefined
      loading.value = false
    }
  }
}

function inlinePlayer() {
  return scroller.value?.querySelector<HTMLVideoElement>('.project-gallery__inline-player')
}

function stopInlinePlayback() {
  const player = inlinePlayer()
  inlinePlayback.value = undefined
  inlinePlaying.value = false
  if (player) {
    player.pause()
    player.removeAttribute('src')
    player.load()
  }
}

async function playInline(item: ProjectGalleryItem, refreshAuthorization = false) {
  if (!props.active || !props.token || loading.value || writing.value) return
  stopInlinePlayback()
  const request: InlinePlayback = { key: itemKey(item), state: 'waiting' }
  inlinePlayback.value = request
  if (refreshAuthorization || Date.now() >= mediaExpiresAt) await loadPage(true)
  if (inlinePlayback.value !== request) return
  const current = gallery.value?.items.find(candidate => candidate.id === item.id && candidate.kind === 'video')
  if (!current) {
    stopInlinePlayback()
    return
  }
  inlinePlayback.value = { key: itemKey(current), state: 'open' }
  await nextTick()
  if (inlinePlayback.value?.key === itemKey(current) && inlinePlayback.value.state === 'open') {
    void inlinePlayer()?.play().catch(() => undefined)
  }
}

function isPlayingInline(item: ProjectGalleryItem) {
  return inlinePlayback.value?.key === itemKey(item) && inlinePlaying.value
}

function updateInlinePlaying(item: ProjectGalleryItem, event: Event) {
  if (inlinePlayback.value?.key !== itemKey(item) || inlinePlayback.value.state !== 'open') return
  const player = event.currentTarget as HTMLVideoElement
  inlinePlaying.value = !player.paused && !player.ended
}

function toggleInlinePlayback(item: ProjectGalleryItem) {
  if (!props.active || !props.token || loading.value || writing.value) return
  if (inlinePlayback.value?.key !== itemKey(item) || inlinePlayback.value.state !== 'open') {
    void playInline(item)
    return
  }
  const player = inlinePlayer()
  if (!player) return
  if (player.paused || player.ended) void player.play().catch(() => undefined)
  else player.pause()
}

function inlinePlaybackFailed(item: ProjectGalleryItem) {
  if (inlinePlayback.value?.key !== itemKey(item) || inlinePlayback.value.state !== 'open') return
  inlinePlaying.value = false
  inlinePlayback.value = { key: itemKey(item), state: 'failed' }
}

function refreshGallery() {
  stopInlinePlayback()
  void loadPage(true, true)
}

function operationMessage(error: unknown, fallback: string) {
  return error instanceof Error ? userErrorMessage(error.message) : fallback
}

function isSelectable(item: ProjectGalleryItem) {
  return Boolean(item.canPin || item.canDelete)
}

function supportsAction(item: ProjectGalleryItem, action: ProjectGalleryBatchAction) {
  if (action === 'recycle') return Boolean(item.canDelete)
  return Boolean(item.canPin && (action === 'pin' ? !item.isPinned : item.isPinned))
}

function canCheckItem(item: ProjectGalleryItem) {
  return isSelectable(item) && (!allMatching.value || Date.parse(item.uploadedAt) <= Date.parse(allMatching.value.asOf))
}

function isChecked(item: ProjectGalleryItem) {
  if (!canCheckItem(item)) return false
  return allMatching.value ? !allMatching.value.excluded.has(item.id) : checked.value.has(item.id)
}

function clearSelection() {
  checked.value = new Map()
  allMatching.value = undefined
  batchNotice.value = ''
  pendingOperation = undefined
}

function selectAllMatching() {
  const page = gallery.value
  if (!page?.selectionAsOf || !canSelectAll.value || writing.value) return
  clearSelection()
  allMatching.value = { kind: mediaKind(), asOf: page.selectionAsOf, total: page.total, excluded: new Set() }
}

function invertSelection(items: ProjectGalleryItem[]) {
  if (writing.value || loading.value) return
  batchNotice.value = ''
  pendingOperation = undefined
  const matching = allMatching.value
  if (matching) {
    const excluded = new Set(matching.excluded)
    for (const item of items.filter(canCheckItem)) {
      if (!excluded.delete(item.id)) excluded.add(item.id)
    }
    allMatching.value = { ...matching, excluded }
  } else {
    const next = new Map(checked.value)
    for (const item of items.filter(isSelectable)) {
      if (!next.delete(item.id)) next.set(item.id, item)
    }
    checked.value = next
  }
}

function removeFromSelection(item: ProjectGalleryItem) {
  if (!isChecked(item)) return
  const matching = allMatching.value
  if (matching) {
    allMatching.value = { ...matching, excluded: new Set([...matching.excluded, item.id]) }
  } else {
    const next = new Map(checked.value)
    next.delete(item.id)
    checked.value = next
  }
  pendingOperation = undefined
}

function actionMessage(message: string) {
  return ({ cancel }: { cancel: () => void }) => {
    cancelEditDialog = cancel
    return h('span', message)
  }
}

function withOperationId(action: ProjectGalleryBatchAction, selection: ProjectGallerySelection) {
  const key = JSON.stringify([action, selection])
  if (pendingOperation?.key !== key) pendingOperation = { key, id: createClientUuid() }
  return { ...selection, operationId: pendingOperation.id }
}

async function applyBatch(action: ProjectGalleryBatchAction) {
  const { projectId, token } = props
  if (!token || writing.value || loading.value) return
  const matching = allMatching.value
  const fileIds = Array.from(checked.value.values()).filter(item => supportsAction(item, action)).map(item => item.id)
  const selection: ProjectGallerySelection = matching
    ? { allMatching: true, selectionAsOf: matching.asOf, excludedIds: Array.from(matching.excluded), kind: matching.kind }
    : { fileIds }
  const count = matching ? selectionCount.value : fileIds.length
  if (!count) return
  const scope = writeScope
  const request = new AbortController()
  batchRequest = request
  batchAction.value = action
  batchNotice.value = ''
  try {
    if (action === 'recycle') {
      const targets = matching ? '将已选结果中具有删除权限的文件' : `将选中的 ${count} 个文件`
      await ElMessageBox.confirm(actionMessage(`确认${targets}移入回收站？历史版本会保留。`), '批量移入回收站', {
        type: 'warning', confirmButtonText: '移入回收站', cancelButtonText: '取消',
      })
      if (scope !== writeScope) return
      cancelEditDialog = undefined
    }
    stopInlinePlayback()
    const result = await batchProjectGallery(projectId, action, withOperationId(action, selection), token, request.signal)
    if (scope !== writeScope) return
    pendingOperation = undefined
    const verb = action === 'pin' ? '置顶' : action === 'unpin' ? '取消置顶' : '移入回收站'
    if (!result.skipped) clearSelection()
    batchNotice.value = result.skipped
      ? `已${verb} ${result.changed} 项，另有 ${result.skipped} 项未执行。请选择仍可操作的文件后重试。`
      : result.changed ? `已${verb} ${result.changed} 项。` : `没有需要${verb}的文件。`
    await loadPage(true)
  } catch (error) {
    if (scope === writeScope && error !== 'cancel' && error !== 'close' && !request.signal.aborted) {
      batchNotice.value = operationMessage(error, '批量操作暂未完成，请重试。')
    }
  } finally {
    if (batchRequest === request) {
      batchRequest = undefined
      batchAction.value = undefined
      cancelEditDialog = undefined
    }
  }
}

function stopWrites() {
  writeScope++
  batchRequest?.abort()
  batchRequest = undefined
  batchAction.value = undefined
  clearSelection()
  uploadRequest?.abort()
  uploadRequest = undefined
  uploadProgress.value = undefined
  cancelingUpload.value = false
  uploadFailures.value = []
  editingFileId.value = ''
}

function chooseFiles(event: Event) {
  const input = event.target as HTMLInputElement
  const files = Array.from(input.files ?? [])
  input.value = ''
  if (files.length) void uploadBatch(files, uploadFailures.value)
}

function retryUploads() {
  void uploadBatch(retryableUploads.value.map(item => item.file), uploadFailures.value.filter(item => !item.retryable))
}

function cancelUpload() {
  if (!uploadRequest || !uploadProgress.value || uploadProgress.value.percent >= 95) return
  cancelingUpload.value = true
  uploadRequest.abort()
}

async function uploadBatch(files: File[], retained: UploadFailure[]) {
  const folderId = gallery.value?.folderId
  const { projectId, token } = props
  if (!folderId || !token || !canUpload.value || writing.value || loading.value) return
  const accepted = new Set(allowedExtensions.value)
  const maxBytes = gallery.value?.maxUploadBytes ?? 2 * 1024 * 1024 * 1024
  const failures = [...retained]
  const queue = files.filter(file => {
    const reason = !accepted.has(projectFileExtension(file.name)) ? '此文件格式不支持在图库中上传。'
      : file.size === 0 ? '文件为空。' : file.size > maxBytes ? '文件超过项目文件上传大小限制。' : ''
    if (reason) failures.push({ file, reason, retryable: false })
    return !reason
  })
  uploadFailures.value = [...failures]
  if (!queue.length) return
  const request = new AbortController()
  uploadRequest = request
  uploadProgress.value = { name: queue[0]!.name, index: 1, total: queue.length, percent: 0 }
  let uploaded = 0
  let receivedUncertainResult = false
  let nextIndex = 0
  try {
    const existing = await listProjectFiles(projectId, folderId, false, token, request.signal)
    const usedNames = new Set(existing.map(item => normalizedFileName(item.fileName)))
    for (const [index, original] of queue.entries()) {
      nextIndex = index
      if (request.signal.aborted) {
        failures.push(...queue.slice(index).map(file => ({ file, reason: '上传已取消。', retryable: true })))
        break
      }
      let file = original
      if (usedNames.has(normalizedFileName(file.name))) {
        const renamed = fileWithDateSuffix(file, usedNames)
        try {
          await ElMessageBox.confirm(`“${file.name}”已存在，将保存为“${renamed.name}”，原文件会保留。`, '检测到同名文件', {
            confirmButtonText: '按新名称上传', cancelButtonText: '跳过',
          })
        } catch { continue }
        if (request.signal.aborted) {
          failures.push(...queue.slice(index).map(file => ({ file, reason: '上传已取消。', retryable: true })))
          break
        }
        file = renamed
      }
      uploadProgress.value = { name: file.name, index: index + 1, total: queue.length, percent: 0 }
      try {
        await uploadProjectFile(projectId, folderId, file, token, '', percent => {
          if (uploadRequest === request && uploadProgress.value) uploadProgress.value.percent = percent
        }, request.signal)
        usedNames.add(normalizedFileName(file.name))
        uploaded++
      } catch (error) {
        const uncertain = error instanceof ProjectFileUploadReceiptUnknownError
        if (uncertain) {
          receivedUncertainResult = true
          usedNames.add(normalizedFileName(file.name))
        }
        failures.push({ file, reason: request.signal.aborted ? '上传已取消。' : operationMessage(error, '文件上传失败。'), retryable: !uncertain })
      }
    }
  } catch (error) {
    const reason = request.signal.aborted ? '上传已取消。' : operationMessage(error, '文件夹读取失败，请重试上传。')
    failures.push(...queue.slice(nextIndex).map(file => ({ file, reason, retryable: true })))
  } finally {
    if (uploadRequest === request) {
      uploadRequest = undefined
      uploadProgress.value = undefined
      cancelingUpload.value = false
      uploadFailures.value = [...failures]
      if (uploaded) ElMessage.success(`已上传 ${uploaded} 个文件。`)
      if (uploaded || receivedUncertainResult) await loadPage(true)
    }
  }
}

async function renameItem(item: ProjectGalleryItem, name: string) {
  const { projectId, token } = props
  const scope = writeScope
  if (!token || !item.canRename || writing.value || loading.value) throw new Error('当前文件暂不可重命名，请重试。')
  if (name === item.fileName) return
  if (!name || projectFileExtension(name) !== projectFileExtension(item.fileName)) throw new Error('请输入文件名，并保留原扩展名。')
  editingFileId.value = item.id
  try {
    const saved = await renameProjectFile(projectId, item.id, name, token)
    if (scope !== writeScope) return
    const renamed = { ...item, fileName: saved.fileName }
    const current = preview.value
    if (gallery.value) gallery.value = { ...gallery.value, items: gallery.value.items.map(candidate => candidate.id === item.id ? renamed : candidate) }
    if (current && selected.value?.id === item.id) {
      preview.value = { ...current, page: { ...current.page, items: current.page.items.map(candidate => candidate.id === item.id ? renamed : candidate) } }
    }
    await loadPage(true)
    const latest = gallery.value
    if (scope === writeScope && selected.value?.id === item.id && latest && latest.page === current?.page.page) {
      restorePreviewItem(latest, item)
    }
  } finally {
    if (scope === writeScope) editingFileId.value = ''
  }
}

function restorePreviewItem(page: ProjectGalleryPage, item: ProjectGalleryItem) {
  const index = page.items.findIndex(candidate => candidate.id === item.id)
  if (index < 0) return false
  if (page.items[index]!.versionId === item.versionId) preview.value = { page, index }
  else showItem(page, index)
  return true
}

async function changePreviewItem(item: ProjectGalleryItem, action: ProjectGalleryBatchAction, event: MouseEvent) {
  const { projectId, token } = props
  const scope = writeScope
  const current = preview.value
  const overlay = dialog.value
  const actionButton = event.currentTarget as HTMLElement
  if (!token || !current || !overlay?.open || selected.value?.id !== item.id || writing.value || loading.value || previewLoading.value
    || !supportsAction(item, action)) return
  editingFileId.value = item.id
  overlay.querySelector('video')?.pause()
  try {
    if (action === 'recycle') {
      await ElMessageBox.confirm(actionMessage(`确认将“${item.fileName}”移入回收站？历史版本会保留。`), '删除文件', {
        appendTo: overlay, type: 'warning', confirmButtonText: '移入回收站', cancelButtonText: '取消',
      })
      if (scope !== writeScope) return
      cancelEditDialog = undefined
      await deleteProjectFile(projectId, item.id, token)
      if (scope !== writeScope) return
      removeFromSelection(item)
      if (preview.value !== current) return
      previewLoading.value = true
      ElMessage.success('文件已移入回收站。')
    } else {
      const result = await batchProjectGallery(projectId, action, withOperationId(action, { fileIds: [item.id] }), token)
      if (scope !== writeScope || preview.value !== current) return
      pendingOperation = undefined
      if (!result.matched && !result.changed) throw new Error('当前文件已变更或没有操作权限，请刷新后重试。')
      const updated = { ...item, isPinned: action === 'pin' }
      preview.value = { ...current, page: { ...current.page, items: current.page.items.map(candidate => candidate.id === item.id ? updated : candidate) } }
      ElMessage.success(action === 'pin' ? '文件已置顶。' : '文件已取消置顶。')
    }
    await loadPage(true)
    if (scope !== writeScope || !preview.value) return
    const latest = gallery.value
    if (!latest?.total) {
      closePreview()
      return
    }
    if (action !== 'recycle') {
      if (!restorePreviewItem(latest, item)) {
        if (action === 'pin' && latest.page !== 1) await readPreviewPage(1, 0, item.id, true)
        else closePreview()
      }
    } else {
      const position = Math.min((current.page.page - 1) * current.page.pageSize + current.index, latest.total - 1)
      const targetPage = Math.floor(position / latest.pageSize) + 1
      const nextIndex = position % latest.pageSize
      if (targetPage === latest.page && latest.items[nextIndex]) showItem(latest, nextIndex)
      else if (targetPage !== latest.page) await readPreviewPage(targetPage, nextIndex, undefined, true)
      else closePreview()
    }
  } catch (error) {
    if (scope === writeScope && error !== 'cancel' && error !== 'close') {
      const fallback = action === 'pin' ? '文件置顶失败。' : action === 'unpin' ? '文件取消置顶失败。' : '文件移入回收站失败。'
      ElMessage.error(operationMessage(error, fallback))
    }
  } finally {
    if (scope === writeScope) {
      cancelEditDialog = undefined
      editingFileId.value = ''
      previewLoading.value = false
      if (preview.value) void nextTick(() => {
        if (actionButton.isConnected && selected.value?.id === item.id) actionButton.focus({ preventScroll: true })
        else closeButton.value?.focus({ preventScroll: true })
      })
    }
  }
}

function selectFilter(value: Filter) {
  if (filter.value === value) return
  clearSelection()
  filter.value = value
  pageNumber.value = 1
  if (scroller.value) scroller.value.scrollTop = 0
  void loadPage()
}

function selectPage(page: number) {
  pageNumber.value = page
  if (scroller.value) scroller.value.scrollTop = 0
  void loadPage()
}

function showItem(page: ProjectGalleryPage, index: number) {
  preview.value = { page, index }
  previewError.value = ''
  mediaState.value = 'loading'
  mediaRevision.value++
  zoom.value = 1
  rotation.value = 0
  if (previewViewport.value) {
    previewViewport.value.scrollLeft = 0
    previewViewport.value.scrollTop = 0
  }
}

function openPreview(page: ProjectGalleryPage, index: number, event: MouseEvent) {
  const opener = event.currentTarget as HTMLElement
  returnFocus = opener.closest('.project-gallery__item')?.querySelector<HTMLButtonElement>('.project-gallery__card') ?? opener
  returnScroll = scroller.value?.scrollTop ?? 0
  stopInlinePlayback()
  showItem(page, index)
  if (Date.now() >= mediaExpiresAt) void readPreviewPage(page.page, index, page.items[index]?.id)
  void nextTick(() => {
    if (!preview.value || !dialog.value || dialog.value.open) return
    dialog.value.showModal()
    closeButton.value?.focus({ preventScroll: true })
  })
}

function closePreview(restore = true) {
  const dismiss = cancelEditDialog
  cancelEditDialog = undefined
  dismiss?.()
  previewRequest?.abort()
  previewRequest = undefined
  previewLoading.value = false
  if (dialog.value?.open) dialog.value.close()
  preview.value = undefined
  const button = returnFocus
  const scroll = returnScroll
  returnFocus = undefined
  if (restore && button && props.active) void nextTick(() => {
    if (scroller.value) scroller.value.scrollTop = scroll
    if (button.isConnected) button.focus({ preventScroll: true })
    else (scroller.value?.querySelector<HTMLButtonElement>('.project-gallery__card')
      ?? scroller.value?.closest('.project-gallery')?.querySelector<HTMLButtonElement>('[aria-pressed="true"]'))?.focus({ preventScroll: true })
  })
}

async function readPreviewPage(page: number, index: number, retainItem?: string, closeIfUnavailable = false) {
  if (!props.token || !preview.value) return
  previewRequest?.abort()
  const request = new AbortController()
  previewRequest = request
  previewLoading.value = true
  previewError.value = ''
  try {
    const result = await listProjectGallery(props.projectId, page, pageSize, mediaKind(), props.token, request.signal)
    if (request.signal.aborted || !preview.value) return
    recordMediaExpiry(result)
    const target = retainItem ? result.items.findIndex(item => item.id === retainItem) : index
    if (target < 0 || !result.items[target]) {
      if (closeIfUnavailable) {
        closePreview()
        return
      }
      mediaState.value = 'failed'
      previewError.value = '此媒体已移除或无法查看，请关闭预览后重试。'
      return
    }
    showItem(result, target)
  } catch (error) {
    if (!request.signal.aborted) {
      if (closeIfUnavailable) closePreview()
      else {
        mediaState.value = 'failed'
        previewError.value = requestMessage(error)
      }
    }
  } finally {
    if (previewRequest === request) {
      previewRequest = undefined
      previewLoading.value = false
    }
  }
}

function navigatePreview(delta: number) {
  const current = preview.value
  if (!current || previewLoading.value || writing.value) return
  const position = selectedPosition.value + delta
  if (position < 0 || position >= current.page.total) return
  const page = Math.floor(position / current.page.pageSize) + 1
  const index = position % current.page.pageSize
  if (page !== current.page.page) void readPreviewPage(page, index)
  else if (Date.now() >= mediaExpiresAt) void readPreviewPage(page, index, current.page.items[index]?.id)
  else showItem(current.page, index)
}

function retryPreview() {
  const current = preview.value
  if (current && selected.value) void readPreviewPage(current.page.page, current.index, selected.value.id)
}

function setZoom(value: number) {
  const viewport = previewViewport.value
  const previous = zoom.value
  const width = viewport?.clientWidth ?? 0
  const height = viewport?.clientHeight ?? 0
  const x = ((viewport?.scrollLeft ?? 0) + width / 2) / previous
  const y = ((viewport?.scrollTop ?? 0) + height / 2) / previous
  zoom.value = Math.max(1, Math.min(3, value))
  if (viewport) void nextTick(() => {
    viewport.scrollLeft = x * zoom.value - width / 2
    viewport.scrollTop = y * zoom.value - height / 2
  })
}

function handlePreviewKey(event: KeyboardEvent) {
  if (writing.value || event.altKey || event.ctrlKey || event.metaKey || event.target instanceof HTMLVideoElement
    || event.target instanceof HTMLInputElement) return
  if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') {
    event.preventDefault()
    navigatePreview(event.key === 'ArrowLeft' ? -1 : 1)
  }
}

function authorizationChanged() {
  closePreview(false)
  stopWrites()
  mediaExpiresAt = Infinity
  videoDurations.value.clear()
  void loadPage()
}

window.addEventListener('pdm-authorization-changed', authorizationChanged)

watch(() => [props.projectId, props.token, props.active] as const, ([projectId, token, active], previous) => {
  stopInlinePlayback()
  closePreview(false)
  stopWrites()
  if (projectId !== previous?.[0] || token !== previous?.[1]) {
    mediaExpiresAt = Infinity
    videoDurations.value.clear()
  }
  if (projectId !== previous?.[0]) {
    filter.value = 'all'
    pageNumber.value = 1
    if (scroller.value) scroller.value.scrollTop = 0
  }
  if (active) void loadPage()
  else listRequest?.abort()
}, { immediate: true })

onBeforeUnmount(() => {
  window.removeEventListener('pdm-authorization-changed', authorizationChanged)
  listRequest?.abort()
  stopWrites()
  stopInlinePlayback()
  closePreview(false)
})
</script>

<template>
  <section v-if="active" class="project-gallery" aria-label="项目图库">
    <header class="project-gallery__toolbar">
      <div class="pdm-tabs pdm-segmented project-gallery__filters" role="group" aria-label="媒体类型">
        <button v-for="option in filters" :key="option.value" type="button" :aria-pressed="filter === option.value"
          :class="{ 'is-active': filter === option.value }" :disabled="writing" @click="selectFilter(option.value)">{{ option.text }}</button>
      </div>
      <div class="project-gallery__actions">
        <div v-if="showSelectionActions || batchNotice || batchAction" class="project-gallery__selection" role="group" aria-label="图库多选操作">
          <p v-if="batchNotice || batchAction" class="project-gallery__batch-status" role="status">
            {{ batchNotice || '正在处理所选文件…' }}
          </p>
          <template v-if="showSelectionActions">
            <span role="status" class="project-gallery__selection-count">
              {{ allMatching ? `已选当前筛选结果 ${selectionCount} 项，按操作权限执行` : `已选 ${selectionCount} 项` }}
            </span>
            <button v-if="canSelectAll" type="button" class="pdm-secondary-action" :disabled="writing || loading || Boolean(allMatching && !allMatching.excluded.size)"
              @click="selectAllMatching">全选</button>
            <button type="button" class="pdm-secondary-action" :disabled="writing || loading || !gallery?.items.some(canCheckItem)"
              @click="invertSelection(gallery?.items ?? [])">反选本页</button>
            <button type="button" class="pdm-secondary-action" :disabled="writing || !selectionCount" @click="clearSelection">清除选择</button>
            <button v-for="action in availableActions" :key="action.value" type="button" :disabled="writing || loading"
              :class="action.value === 'recycle' ? 'pdm-danger-action' : 'pdm-secondary-action'" @click="applyBatch(action.value)">{{ action.text }}</button>
          </template>
        </div>
        <button type="button" class="pdm-secondary-action" :disabled="writing || loading" @click="refreshGallery">刷新</button>
        <template v-if="canUpload">
          <input ref="filePicker" type="file" multiple hidden :accept="allowedExtensions.join(',')" @change="chooseFiles" />
          <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="writing || loading"
            @click="filePicker?.click()">上传文件</button>
        </template>
        <button v-if="canOpenFolder && gallery?.folderId" type="button" class="pdm-secondary-action" :disabled="writing || loading"
          @click="emit('open-folder', gallery.folderId)">打开文件夹</button>
      </div>
    </header>


    <div v-if="uploadProgress" class="project-gallery__upload" role="status">
      <span :title="uploadProgress.name">{{ cancelingUpload ? '正在取消上传…' : `上传 ${uploadProgress.index}/${uploadProgress.total} ${uploadProgress.name}` }}</span>
      <progress aria-label="上传进度" :value="uploadProgress.percent" max="100" />
      <span>{{ uploadProgress.percent }}%</span>
      <button type="button" class="pdm-secondary-action" :disabled="cancelingUpload || uploadProgress.percent >= 95" @click="cancelUpload">取消上传</button>
    </div>
    <div v-if="uploadFailures.length" class="project-gallery__upload-issues" role="status">
      <ul><li v-for="(failure, index) in uploadFailures" :key="index">{{ failure.file.name }}　{{ failure.reason }}</li></ul>
      <button v-if="canUpload && retryableUploads.length" type="button" class="pdm-secondary-action" :disabled="writing || loading" @click="retryUploads">重试上传</button>
    </div>
    <div ref="scroller" class="project-gallery__scroller" :aria-busy="loading">
      <p v-if="loading && !gallery" class="project-gallery__empty" role="status">正在读取项目图库…</p>
      <div v-else-if="loadError" class="project-gallery__empty" role="status">
        <p>{{ loadError }}</p><button type="button" class="pdm-secondary-action" @click="loadPage()">重试</button>
      </div>
      <p v-else-if="!gallery?.items.length" class="project-gallery__empty" role="status">
        {{ gallery?.folderId ? (filter === 'image' ? '暂无图片' : filter === 'video' ? '暂无视频' : '暂无图片或视频') : '暂无可查看的「照片视频」文件夹' }}
      </p>
      <ul v-else class="project-gallery__grid" aria-label="项目媒体">
        <li v-for="(item, index) in gallery.items" :key="itemKey(item)" class="project-gallery__item" :class="{ 'is-checked': isChecked(item) }">
          <button type="button" class="project-gallery__card cover-button" aria-haspopup="dialog" :disabled="writing || loading" :aria-label="`预览${item.kind === 'video' ? '视频' : '图片'} ${item.fileName}`"
            @click="openPreview(gallery!, index, $event)">
            <span class="project-gallery__cover" :class="{ 'is-video': item.kind === 'video' }">
              <img v-if="item.hasThumbnail !== false && !thumbnailsUnavailable.has(itemKey(item))" :src="thumbnailUrl(item)" alt=""
                :loading="index < 4 ? 'eager' : 'lazy'" decoding="async" draggable="false"
                @error="thumbnailsUnavailable.add(itemKey(item))" />
              <component :is="item.kind === 'video' ? Film : ImageIcon" v-else :size="40" aria-hidden="true" />
              <small v-if="item.isPinned" class="project-gallery__pin"><Pin :size="13" aria-hidden="true" />置顶</small>
              <small v-if="item.kind === 'video' && videoDurations.has(itemKey(item))" class="project-gallery__duration">{{ videoDuration(item) }}</small>
            </span>
          </button>
          <span class="project-gallery__caption">
            <ProjectGalleryInlineName :file-name="item.fileName" :editable="Boolean(item.canRename)" :disabled="writing || loading"
              :save-name="name => renameItem(item, name)" />
          </span>
          <label class="project-gallery__check" :title="canCheckItem(item) ? `选择 ${item.fileName}` : '此文件不在当前可操作范围内'">
            <input type="checkbox" :aria-label="`选择 ${item.fileName}`" :checked="isChecked(item)" :disabled="writing || loading || !canCheckItem(item)"
              @change="invertSelection([item])" />
          </label>
          <div v-if="item.kind === 'video'" class="project-gallery__video-cover">
            <template v-if="inlinePlayback?.key === itemKey(item)">
              <video v-if="inlinePlayback.state === 'open'" :src="projectGalleryMediaUrl(projectId, item)" :aria-label="`卡片视频 ${item.fileName}`"
                class="project-gallery__inline-player" tabindex="0" controls controlslist="nodownload nofullscreen" playsinline preload="metadata"
                @loadedmetadata="rememberVideoDuration(item, $event)" @durationchange="rememberVideoDuration(item, $event)"
                @play="updateInlinePlaying(item, $event)" @pause="updateInlinePlaying(item, $event)" @ended="updateInlinePlaying(item, $event)"
                @error="inlinePlaybackFailed(item)">当前浏览器无法播放此视频。</video>
              <p v-else-if="inlinePlayback.state === 'waiting'" class="project-gallery__video-status" role="status">正在读取视频…</p>
              <div v-else class="project-gallery__video-status" role="status">
                <span>视频暂时无法播放。</span><button type="button" class="pdm-secondary-action" @click="playInline(item, true)">重试播放</button>
              </div>
            </template>
            <button v-if="inlinePlayback?.key !== itemKey(item) || inlinePlayback.state === 'open'" type="button"
              class="project-gallery__play cover-preview-button" :class="{ 'is-playing': isPlayingInline(item) }"
              :aria-label="`${isPlayingInline(item) ? '暂停' : '播放'}视频 ${item.fileName}`"
              :title="isPlayingInline(item) ? '暂停播放' : '在卡片中播放'" :disabled="writing || loading" @click="toggleInlinePlayback(item)">
              <span v-if="isPlayingInline(item)" class="project-gallery__pause-icon" aria-hidden="true" />
              <Play v-else :size="27" aria-hidden="true" />
            </button>
            <button type="button" class="project-gallery__enlarge cover-preview-button" aria-haspopup="dialog" :aria-label="`放大视频 ${item.fileName}`"
              title="放大视频" :disabled="writing || loading" @click="openPreview(gallery!, index, $event)"><Maximize2 :size="16" aria-hidden="true" /></button>
          </div>
        </li>
      </ul>
      <nav v-if="gallery && totalPages > 1" class="project-gallery__pagination" aria-label="图库分页">
        <button type="button" class="pdm-icon-button" aria-label="上一页" :disabled="writing || loading || pageNumber <= 1" @click="selectPage(pageNumber - 1)"><ChevronLeft :size="16" /></button>
        <span>{{ pageNumber }} / {{ totalPages }}</span>
        <button type="button" class="pdm-icon-button" aria-label="下一页" :disabled="writing || loading || pageNumber >= totalPages" @click="selectPage(pageNumber + 1)"><ChevronRight :size="16" /></button>
      </nav>
    </div>
  </section>

  <Teleport to="body">
    <dialog v-if="selected && preview" ref="dialog" class="project-gallery-preview" aria-label="媒体预览"
      @cancel.prevent="!writing && closePreview()" @keydown="handlePreviewKey">
      <header class="project-gallery-preview__header">
        <div class="project-gallery-preview__title">
          <h2><ProjectGalleryInlineName :key="itemKey(selected)" :file-name="selected.fileName" :editable="Boolean(selected.canRename)"
            :disabled="writing || loading || previewLoading" :save-name="name => renameItem(selected!, name)" /></h2>
          <p v-if="selected.folderPath" :title="selected.folderPath">{{ selected.folderPath }}</p>
        </div>
        <div v-if="selected.kind === 'image'" class="project-gallery-preview__actions" aria-label="图片缩放">
          <button type="button" class="cover-preview-button" aria-label="缩小图片" title="缩小" :disabled="writing || zoom === 1 || mediaState !== 'ready'" @click="setZoom(zoom - .5)"><ZoomOut :size="19" /></button>
          <button type="button" class="cover-preview-button" aria-label="恢复原比例" title="适合窗口" :disabled="writing || zoom === 1" @click="setZoom(1)">{{ zoom * 100 }}%</button>
          <button type="button" class="cover-preview-button" aria-label="放大图片" title="放大" :disabled="writing || zoom === 3 || mediaState !== 'ready'" @click="setZoom(zoom + .5)"><ZoomIn :size="19" /></button>
        </div>
        <div v-if="selected.kind === 'image'" class="project-gallery-preview__actions" role="group" aria-label="图片旋转">
          <button type="button" class="cover-preview-button" aria-label="向左旋转" title="向左旋转 90°" :disabled="writing || mediaState !== 'ready'" @click="rotation = (rotation + 270) % 360"><RotateCcw :size="19" /></button>
          <button type="button" class="cover-preview-button" aria-label="向右旋转" title="向右旋转 90°" :disabled="writing || mediaState !== 'ready'" @click="rotation = (rotation + 90) % 360"><RotateCw :size="19" /></button>
        </div>
        <div v-if="selected.canPin || selected.canDelete" class="project-gallery-preview__actions" role="group" aria-label="媒体操作">
          <button v-if="selected.canPin" type="button" class="cover-preview-button" :aria-label="`${selected.isPinned ? '取消置顶' : '置顶'} ${selected.fileName}`"
            :title="selected.isPinned ? '取消置顶' : '置顶'" :aria-pressed="Boolean(selected.isPinned)" :disabled="writing || loading || previewLoading"
            @click="changePreviewItem(selected, selected.isPinned ? 'unpin' : 'pin', $event)"><component :is="selected.isPinned ? PinOff : Pin" :size="17" /></button>
          <button v-if="selected.canDelete" type="button" class="cover-preview-button pdm-danger-action" :aria-label="`删除 ${selected.fileName}`" title="移入回收站"
            :disabled="writing || loading || previewLoading" @click="changePreviewItem(selected, 'recycle', $event)"><Trash2 :size="17" /></button>
        </div>
        <button ref="closeButton" type="button" class="cover-preview-button" aria-label="关闭预览" title="关闭预览" :disabled="writing" @click="closePreview()"><X :size="24" /></button>
      </header>
      <div class="project-gallery-preview__body">
        <button type="button" class="cover-preview-button" aria-label="上一项" title="上一项"
          :disabled="writing || previewLoading || selectedPosition === 0" @click="navigatePreview(-1)"><ChevronLeft :size="28" /></button>
        <div ref="previewViewport" class="project-gallery-preview__viewport">
          <span v-if="previewLoading || mediaState === 'loading'" class="project-gallery-preview__status" role="status">正在读取媒体…</span>
          <div v-if="mediaState === 'failed' && !previewLoading" class="project-gallery-preview__status" role="status">
            <p>{{ previewError || '媒体暂时无法预览，请重试。' }}</p><button type="button" @click="retryPreview">重试</button>
          </div>
          <div v-if="!previewLoading && mediaState !== 'failed'" class="project-gallery-preview__surface"
            :style="selected.kind === 'image' ? { width: `${zoom * 100}%`, height: `${zoom * 100}%` } : undefined">
            <img v-if="selected.kind === 'image'" :key="mediaRevision" :src="previewUrl" :alt="selected.fileName"
              :class="{ 'is-quarter-turn': rotation % 180 !== 0 }" :style="{ '--photo-rotation': `${rotation}deg` }"
              draggable="false" @load="mediaState = 'ready'" @error="mediaState = 'failed'" />
            <video v-else :key="mediaRevision" :src="previewUrl" :aria-label="selected.fileName" controls controlslist="nodownload" playsinline preload="metadata"
              @loadedmetadata="mediaState = 'ready'; rememberVideoDuration(selected, $event)" @durationchange="rememberVideoDuration(selected, $event)"
              @error="mediaState = 'failed'">当前浏览器无法播放此视频。</video>
          </div>
        </div>
        <button type="button" class="cover-preview-button" aria-label="下一项" title="下一项"
          :disabled="writing || previewLoading || selectedPosition >= preview.page.total - 1" @click="navigatePreview(1)"><ChevronRight :size="28" /></button>
      </div>
      <footer class="project-gallery-preview__footer">
        <span aria-live="polite">{{ selectedPosition + 1 }} / {{ preview.page.total }}</span>
        <p v-if="selected.description" :title="selected.description">{{ selected.description }}</p>
      </footer>
    </dialog>
  </Teleport>
</template>

<style scoped>
.project-gallery { display: flex; flex: 1 1 auto; flex-direction: column; min-width: 0; min-height: 0; container: project-gallery / inline-size; }
.project-gallery__toolbar { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 8px; padding: 10px 0; }
.project-gallery__filters { width: max-content; }
.project-gallery__actions, .project-gallery__selection, .project-gallery__upload, .project-gallery__upload-issues { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
.project-gallery__actions { min-width: 0; max-width: 100%; margin-inline-start: auto; justify-content: flex-end; }
.project-gallery__selection-count { color: var(--pdm-muted); font-size: 13px; }
.project-gallery__selection > button { width: auto; min-width: 80px; padding-inline: 10px; }
.project-gallery__batch-status { margin: 0; color: var(--pdm-text); font-size: 13px; }
.project-gallery__upload, .project-gallery__upload-issues { padding: 4px 0 10px; }
.project-gallery__upload span:first-child { max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.project-gallery__upload progress { max-width: 100%; accent-color: var(--pdm-theme-accent, var(--pdm-primary)); }
.project-gallery__upload-issues ul { margin: 0; padding-inline-start: 18px; max-height: 100px; overflow: auto; color: var(--pdm-muted); overflow-wrap: anywhere; }
.project-gallery__scroller { flex: 1 1 auto; min-height: 0; overflow-y: auto; overscroll-behavior: contain; }
.project-gallery__empty { display: grid; min-height: 150px; align-content: center; justify-items: center; gap: 12px; color: var(--pdm-muted); text-align: center; }
.project-gallery__empty p { margin: 0; }
.project-gallery__grid { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 22px 16px; margin: 0; padding: 2px 2px 15px; list-style: none; }
.project-gallery__item { position: relative; min-width: 0; }
.project-gallery__card { display: flex; flex-direction: column; width: 100%; min-width: 0; padding: 0; gap: 8px; border: 0; background: none; color: var(--pdm-text); text-align: start; cursor: pointer; }
.project-gallery__card:focus-visible { outline: 2px solid var(--pdm-theme-accent, var(--pdm-primary)); outline-offset: 2px; border-radius: 8px; }
.project-gallery__cover { position: relative; display: grid; place-items: center; width: 100%; aspect-ratio: 16 / 10; overflow: hidden; border-radius: 8px; background: var(--pdm-surface-muted); color: var(--pdm-muted); }
.project-gallery__item.is-checked .project-gallery__cover { outline: 2px solid var(--pdm-theme-accent, var(--pdm-primary)); outline-offset: -2px; }
.project-gallery__check { position: absolute; z-index: 1; inset: 0 auto auto 0; display: grid; box-sizing: border-box; width: 42px; height: 42px; padding: 6px; place-items: start; cursor: pointer; }
.project-gallery__check input { width: 18px; height: 18px; margin: 0; accent-color: var(--pdm-theme-accent, var(--pdm-primary)); cursor: inherit; }
.project-gallery__check:has(input:disabled) { cursor: default; opacity: .7; }
.project-gallery__pin { position: absolute; inset: 10px auto auto 54px; display: flex; align-items: center; gap: 4px; padding: 4px 7px; border-radius: 999px; color: #fff; background: rgb(14 18 25 / 70%); font-size: 12px; }
.project-gallery__cover.is-video { background: color-mix(in srgb, var(--pdm-surface-muted) 85%, var(--pdm-text)); }
.project-gallery__cover img { position: absolute; inset: 0; width: 100%; height: 100%; object-fit: cover; }
.project-gallery__cover :deep(svg[data-pdm-leading-icon]) { display: block !important; }
.project-gallery__video-cover { position: absolute; inset: 0 0 auto; width: 100%; aspect-ratio: 16 / 10; pointer-events: none; }
.project-gallery__inline-player { display: block; width: 100%; height: 100%; border-radius: 8px; object-fit: contain; background: #151820; pointer-events: auto; }
.project-gallery__video-status { position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; flex-wrap: wrap; gap: 6px; margin: 0; padding: 8px; border-radius: 8px; background: var(--pdm-surface-muted); color: var(--pdm-text); text-align: center; }
.project-gallery__video-status button { pointer-events: auto; }
.project-gallery__play, .project-gallery__enlarge { position: absolute; display: grid; place-items: center; width: 44px; height: 44px; padding: 0; border: 0; border-radius: 50%; color: #fff; background: rgb(14 18 25 / 78%); cursor: pointer; pointer-events: auto; }
.project-gallery__play { inset: 50% auto auto 50%; width: 66px; height: 66px; transform: translate(-50%, -50%); background: rgb(14 18 25 / 55%); }
@media (hover: hover) and (pointer: fine) {
  .project-gallery__video-cover:not(:hover) .project-gallery__play.is-playing:not(:focus-visible) { opacity: 0; pointer-events: none; }
}
.project-gallery__enlarge { inset: 10px 10px auto auto; }
.project-gallery__play:focus-visible, .project-gallery__enlarge:focus-visible { outline: 2px solid #8ec9ff; outline-offset: 2px; }
.project-gallery__play svg { fill: currentColor; }
.project-gallery__pause-icon { position: relative; width: 27px; height: 27px; }
.project-gallery__pause-icon::before { content: ''; position: absolute; inset: 3px 5px; border-inline: 6px solid currentColor; }
.project-gallery__duration { position: absolute; inset: auto auto 10px 10px; padding: 4px 8px; border-radius: 999px; color: #fff; background: rgb(14 18 25 / 78%); font-size: 12px; font-variant-numeric: tabular-nums; }
.project-gallery__caption { display: grid; width: 100%; margin-top: 8px; font-size: 14px; line-height: 20px; }
.project-gallery__pagination { display: flex; align-items: center; justify-content: center; gap: 12px; padding: 8px 0 14px; color: var(--pdm-muted); }
@container project-gallery (max-width: 840px) { .project-gallery__grid { grid-template-columns: repeat(2, minmax(0, 1fr)); } }
@container project-gallery (max-width: 515px) { .project-gallery__grid { grid-template-columns: minmax(0, 1fr); } }

.project-gallery-preview { position: fixed; box-sizing: border-box; inset: 0; width: 100vw; height: 100dvh; max-width: none; max-height: none; margin: 0; padding: 0; border: 0; color: var(--pdm-text); background: var(--pdm-bg); }
.project-gallery-preview[open] { display: grid; grid-template-rows: auto minmax(0, 1fr) auto; }
.project-gallery-preview::backdrop { background: var(--pdm-bg, transparent); }
.project-gallery-preview__header { display: flex; align-items: center; gap: 16px; padding: 10px 16px; }
.project-gallery-preview__title { flex: 1; min-width: 0; }
.project-gallery-preview__title :is(h2, p), .project-gallery-preview__footer p { margin: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.project-gallery-preview__title h2 { font-size: 16px; line-height: 24px; }
.project-gallery-preview__title p, .project-gallery-preview__footer { color: var(--pdm-muted); font-size: 12px; line-height: 18px; }
.project-gallery-preview button { display: inline-flex; justify-content: center; align-items: center; flex: 0 0 auto; min-height: 32px; min-width: 32px; padding: 4px; border: 0; border-radius: 999px; background: var(--pdm-selection-bg); color: inherit; cursor: pointer; }
.project-gallery-preview button:hover:not(:disabled) { background: var(--pdm-theme-accent-soft-strong); }
.project-gallery-preview button:disabled { opacity: .45; cursor: default; }
.project-gallery-preview button:focus-visible { outline: 2px solid var(--pdm-theme-accent); outline-offset: 2px; }
.project-gallery-preview__actions { display: flex; align-items: center; gap: 4px; }
.project-gallery-preview__actions button[aria-label='恢复原比例'] { min-width: 44px; }
.project-gallery-preview__body { display: grid; grid-template-columns: auto minmax(0, 1fr) auto; align-items: center; gap: 8px; padding: 0 12px; min-height: 0; }
.project-gallery-preview__viewport { position: relative; align-self: stretch; min-height: 0; overflow: auto; overscroll-behavior: contain; background: var(--pdm-surface-muted); }
.project-gallery-preview__surface { position: relative; display: grid; place-items: center; width: 100%; height: 100%; container-type: size; overflow: clip; }
.project-gallery-preview__surface :is(img, video) { display: block; width: 100%; height: 100%; min-width: 0; min-height: 0; object-fit: contain; }
.project-gallery-preview__surface img { position: absolute; top: 50%; left: 50%; transform: translate(-50%, -50%) rotate(var(--photo-rotation)); }
.project-gallery-preview__surface .is-quarter-turn { width: 100cqh; height: 100cqw; }
.project-gallery-preview__status { position: absolute; inset: 0; display: grid; align-content: center; justify-items: center; z-index: 1; padding: 8px; color: var(--pdm-muted); text-align: center; }
.project-gallery-preview__status button { min-width: 80px; height: 28px; }
.project-gallery-preview__footer { display: flex; justify-content: center; gap: 10px; min-height: 34px; padding: 7px 16px; align-items: center; }
.project-gallery-preview__footer span { flex: 0 0 auto; }
@media (max-width: 560px) {
  .project-gallery-preview__header { flex-wrap: wrap; gap: 6px; padding-inline: 8px; }
  .project-gallery-preview__title { flex-basis: 100%; padding-inline-end: 36px; }
  .project-gallery-preview__header > button:last-child { position: absolute; inset: 10px 8px auto auto; }
  .project-gallery-preview__body { gap: 3px; padding-inline: 4px; }
  .project-gallery-preview__body > button { min-width: 28px; padding: 0; }
}
</style>
