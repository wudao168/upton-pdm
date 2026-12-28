<script setup lang="ts">
import PersonName from './PersonName.vue'
import PdfDrawingViewer from './PdfDrawingViewer.vue'
import ProjectSpreadsheetPreview from './ProjectSpreadsheetPreview.vue'
import SearchField from './SearchField.vue'
import UserSelect from './UserSelect'
import { computed, nextTick, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { ElMessage } from '../statusMessage'
import { userErrorMessage } from '../userErrorMessage'
import { ElMessageBox } from 'element-plus'
import { Download, Eye, File, Folder, FolderCog, FolderPlus, History, Pencil, RotateCcw, ShieldCheck, Trash2, Upload, X } from '@lucide/vue'
import type { ControlledDocumentRecycleReadiness, FolderPermissionRule, ManagedDocument, PdmUser, ProjectFile, ProjectFileVersion, ProjectFolder, PublishedElectricalDrawings, RolePermissionSettings } from '../types'
import { createProjectFolder, deleteProjectFile, deleteProjectFolder, downloadProjectFile, getControlledDocumentRecycleReadiness, listControlledDocumentRecycleBin, listProjectFiles, listProjectFileVersions, moveProjectFile, moveProjectFolder, readProjectFileContent, recycleControlledDocument, recycleControlledDocumentsBatch, renameProjectFile, renameProjectFolder, restoreControlledDocument, restoreProjectFile, updateProjectFileDescription, uploadProjectFile } from '../api'
import ArchiveRecycleDialog from './ArchiveRecycleDialog.vue'
import ProjectFileForms from './ProjectFileForms.vue'
import { useDirectoryDisplayName } from '../userDisplay'
import { readFolderDocumentIndex, readFolderDocuments } from '../api'
import { useProjectCenterAccess } from '../projectCenterAccess'
import { fileWithDateSuffix, normalizedFileName } from '../projectFileNames'

const props = defineProps<{
  projectId: string; token: string; companyId?: string; folders: ProjectFolder[]; documents: ManagedDocument[]; users: PdmUser[]; roles: RolePermissionSettings[]
  administrator: boolean; canRecycleDocuments?: boolean; pending: boolean; formPermissions?: readonly string[]; projectPermissions?: readonly string[]
  requestedArchive?: { projectId: string; folderId: string; fileId: string }
  requestedFolder?: { projectId: string; folderId: string } | PublishedElectricalDrawings
  onUpdatePermissions: (folderId: string, permissions: FolderPermissionRule[]) => Promise<ProjectFolder[]>
  onReload: () => Promise<unknown>
}>()
const emit = defineEmits<{ archiveLocated: []; folderLocated: [] }>()
const displayUserName = useDirectoryDisplayName(() => props.users)
const projectAccess = useProjectCenterAccess()
const canReadProjectFiles = computed(() => props.projectPermissions?.includes('project.file.view') ?? true)
const fileOperationAccess = { upload: 4, create: 8, edit: 8, move: 8, delete: 16, download: 2,
  description: 8, rename: 8, relocate: 8, recycle: 16, restore: 16 } as const
interface FolderTreeNode extends ProjectFolder { children: FolderTreeNode[] }
interface MoveFolderTreeNode extends FolderTreeNode { disabled: boolean; children: MoveFolderTreeNode[] }

const selectedFolderId = ref('')
const publishedDrawings = shallowRef<PublishedElectricalDrawings>()
const archivedFormFileId = ref('')
const expandedFolderKeys = ref<string[]>([])
const kindFilter = ref<'all' | 'model' | 'drawing'>('all')
const query = ref('')
const includeDeleted = ref(false)
const projectFiles = ref<ProjectFile[]>([])
const recycledDocuments = ref<ManagedDocument[]>([])
const catalogDocuments = shallowRef<ManagedDocument[]>([])
const documentCounts = shallowRef<Record<string, number> | null>(null)
let legacyCatalog: ManagedDocument[] | undefined
let countsRead: Promise<void> | undefined
let countsRequest = 0
let filesRequest = 0
let fileIndexReady = false
const loadingFiles = ref(false)
const uploadProgress = ref(0)
const uploadingName = ref('')
const uploadInput = ref<HTMLInputElement>()
const editingFileDescriptionId = ref('')
const fileDescriptionDraft = ref('')
const savingFileDescriptionId = ref('')
const mediaPreviewOpen = ref(false)
const mediaPreviewFile = ref<ProjectFile | null>(null)
const mediaPreviewUrl = ref('')
const mediaPreviewLoading = ref(false)
const previewText = ref('')
let previewGeneration = 0
type UploadTarget = { projectId: string; companyId?: string; token: string; folderId: string; folderName: string; electricalProjectId?: string }
let pickerTarget: UploadTarget | null | undefined
const activeUpload = shallowRef<(UploadTarget & { controller: AbortController }) | null>(null)
let versionRequest = 0
const permissionOpen = ref(false)
const permissionRows = ref<FolderPermissionRule[]>([])
const versionOpen = ref(false)
const versionFile = ref<ProjectFile | null>(null)
const versions = ref<ProjectFileVersion[]>([])
const recycleOpen = ref(false)
const archiveRecycleOpen = ref(false)
const recycleLoading = ref(false)
const recycleReadiness = ref<ControlledDocumentRecycleReadiness | null>(null)
const recycleReason = ref('')
const recycleConfirmation = ref('')
const selectedDocumentIds = ref<string[]>([])
const selectedFileIds = ref<string[]>([])
const fileBatchLoading = ref(false)
const batchRecycleOpen = ref(false)
const batchRecycleReason = ref('')
const moveTargetOpen = ref(false)
const moveTargetTitle = ref('')
const moveTargetId = ref('')
const moveExcludedIds = ref<string[]>([])
let resolveMoveTarget: ((folderId: string) => void) | null = null
let rejectMoveTarget: ((reason: 'cancel') => void) | null = null
const accessOptions = [
  { value: 1, label: '查看' }, { value: 2, label: '下载' }, { value: 4, label: '上传' },
  { value: 8, label: '编辑' }, { value: 16, label: '删除' }, { value: 32, label: '管理权限' }, { value: 64, label: '发布' },
]

const visibleFolders = computed(() => props.folders.filter(folder => hasAccess(folder, 1)))
watch(() => [props.token, visibleFolders.value[0]?.rootProjectId, visibleFolders.value] as const, ([token, rootId, folders], previous) => {
  const ids = new Set(folders.map(folder => folder.id))
  const keys = !previous || previous[0] !== token || previous[1] !== rootId
    ? folders.filter(folder => folder.purpose === 'Root').map(folder => folder.id)
    : expandedFolderKeys.value.filter(id => ids.has(id))
  if (keys.length !== expandedFolderKeys.value.length || keys.some((id, index) => id !== expandedFolderKeys.value[index])) expandedFolderKeys.value = keys
}, { immediate: true })
function expandFolder(folder: ProjectFolder) {
  if (!expandedFolderKeys.value.includes(folder.id)) expandedFolderKeys.value = [...expandedFolderKeys.value, folder.id]
}
function collapseFolder(folder: ProjectFolder) {
  expandedFolderKeys.value = expandedFolderKeys.value.filter(id => id !== folder.id)
}
const treeData = computed<FolderTreeNode[]>(() => {
  const map = new Map(visibleFolders.value.map(folder => [folder.id, { ...folder, children: [] as FolderTreeNode[] }]))
  const roots: FolderTreeNode[] = []
  for (const folder of map.values()) {
    const parent = folder.parentFolderId ? map.get(folder.parentFolderId) : undefined
    if (parent) parent.children.push(folder); else roots.push(folder)
  }
  const sort = (items: FolderTreeNode[]) => items.sort((a, b) => a.sortOrder - b.sortOrder || a.name.localeCompare(b.name, 'zh-CN')).forEach(item => sort(item.children))
  sort(roots)
  return roots
})
const selectedFolder = computed(() => visibleFolders.value.find(folder => folder.id === selectedFolderId.value))
const businessFolder = computed(() => selectedFolder.value?.purpose === 'Standard')
// 发布目录（机械发布/电气发布）：只读汇总审批发布流程生成的成品文件，网页不维护。
const releaseFolder = computed(() => selectedFolder.value?.purpose === 'Release')
const documentFolder = computed(() => Boolean(selectedFolder.value) && !businessFolder.value && !releaseFolder.value)
const electricalFolder = computed(() => selectedFolder.value?.purpose === 'ElectricalRoot')
const fileFolder = computed(() => businessFolder.value || releaseFolder.value || electricalFolder.value)
const canUploadSelectedFolder = computed(() => canReadProjectFiles.value && Boolean(selectedFolder.value?.canUploadElectricalDrawings)
  || businessFolder.value && canOperateFiles('upload'))
function newestFirst(left: { id: string; updatedAt?: string }, right: { id: string; updatedAt?: string }) {
  return (Date.parse(right.updatedAt ?? '') || 0) - (Date.parse(left.updatedAt ?? '') || 0) || left.id.localeCompare(right.id)
}
const folderDocuments = computed(() => [...catalogDocuments.value, ...(includeDeleted.value ? recycledDocuments.value : [])].filter(document => document.folderId === selectedFolderId.value))
const modelDocumentCount = computed(() => folderDocuments.value.filter(document => document.kind !== 'Drawing').length)
const drawingDocumentCount = computed(() => folderDocuments.value.filter(document => document.kind === 'Drawing').length)
const displayedDocuments = computed(() => {
  const keyword = query.value.trim().toLocaleLowerCase('zh-CN')
  return folderDocuments.value.filter(document => {
    const matchesKind = kindFilter.value === 'all' || (kindFilter.value === 'model' && document.kind !== 'Drawing') || (kindFilter.value === 'drawing' && document.kind === 'Drawing')
    return matchesKind && (!keyword || `${document.drawingNumber} ${document.name} ${document.fileName}`.toLocaleLowerCase('zh-CN').includes(keyword))
  }).sort(newestFirst)
})
const displayedFiles = computed(() => {
  const keyword = query.value.trim().toLocaleLowerCase('zh-CN')
  const release = publishedDrawings.value
  const files = release?.folderId === selectedFolderId.value ? release.files : projectFiles.value
  return files.filter(file => file.folderId === selectedFolderId.value
    && (!keyword || `${file.fileName} ${file.currentVersion?.uploadedBy ?? ''}`.toLocaleLowerCase('zh-CN').includes(keyword))).sort(newestFirst)
})
const displayedChildFolders = computed(() => {
  const keyword = query.value.trim().toLocaleLowerCase('zh-CN')
  return businessFolder.value
    ? visibleFolders.value.filter(folder => folder.parentFolderId === selectedFolderId.value
      && (!keyword || folder.name.toLocaleLowerCase('zh-CN').includes(keyword)))
    : []
})
const selectableDocuments = computed(() => displayedDocuments.value.filter(document => !document.deletedAt))
const allDisplayedDocumentsSelected = computed(() => selectableDocuments.value.length > 0 && selectableDocuments.value.every(document => selectedDocumentIds.value.includes(document.id)))
const selectableFiles = computed(() => displayedFiles.value.filter(file => !file.deletedAt))
const selectedFiles = computed(() => selectableFiles.value.filter(file => selectedFileIds.value.includes(file.id)))
const allDisplayedFilesSelected = computed(() => selectableFiles.value.length > 0 && selectableFiles.value.every(file => selectedFileIds.value.includes(file.id)))
const standardTargets = computed(() => visibleFolders.value.filter(folder => folder.purpose === 'Standard' && hasAccess(folder, 8)))
const moveTargetTreeData = computed<MoveFolderTreeNode[]>(() => {
  const excluded = new Set(moveExcludedIds.value)
  const clone = (items: FolderTreeNode[]): MoveFolderTreeNode[] => items.map(item => ({
    ...item,
    disabled: item.purpose !== 'Standard' || !hasAccess(item, 8) || excluded.has(item.id),
    children: clone(item.children),
  }))
  return clone(treeData.value)
})

watch(() => props.folders, () => {
  if (!visibleFolders.value.some(folder => folder.id === selectedFolderId.value)) selectedFolderId.value = treeData.value[0]?.id ?? ''
}, { immediate: true, deep: true })
watch([() => props.requestedFolder, visibleFolders], ([request, folders]) => {
  if (request?.projectId !== props.projectId) return
  const folder = folders.find(candidate => candidate.id === request.folderId)
  if (!folder) return
  const parents = new Set<string>()
  let parent = folder.parentFolderId
  while (parent && !parents.has(parent)) {
    const ancestor = folders.find(candidate => candidate.id === parent)
    if (!ancestor) break
    parents.add(ancestor.id)
    parent = ancestor.parentFolderId
  }
  expandedFolderKeys.value = [...new Set([...expandedFolderKeys.value, ...parents])]
  selectFolder(folder)
  if ('files' in request) {
    if (!canReadProjectFiles.value || !hasAccess(folder, 1)) return
    publishedDrawings.value = request
    includeDeleted.value = false
  }
  emit('folderLocated')
}, { immediate: true })
const readScope = computed(() => [props.projectId, props.token, props.companyId, visibleFolders.value, props.documents,
  props.projectPermissions, canReadProjectFiles.value, projectAccess.canViewTab('documents'), props.canRecycleDocuments, includeDeleted.value])
function clearReadScope() {
  filesRequest++; countsRequest++; documentCounts.value = null; legacyCatalog = undefined; countsRead = undefined
  fileIndexReady = false; projectFiles.value = []; catalogDocuments.value = []; recycledDocuments.value = []; loadingFiles.value = false
}
function clearVersions() {
  versionRequest++
  versionOpen.value = false
  versionFile.value = null
  versions.value = []
}
function resetUpload() {
  activeUpload.value = null
  uploadingName.value = ''
  uploadProgress.value = 0
}
function invalidateUpload() {
  activeUpload.value?.controller.abort()
  resetUpload()
  if (pickerTarget) pickerTarget = null
}
function authorizationChanged() {
  publishedDrawings.value = undefined
  mediaPreviewOpen.value = false
  clearMediaPreview()
  clearReadScope()
  clearVersions()
  invalidateUpload()
}
window.addEventListener('pdm-authorization-changed', authorizationChanged)
watch([() => props.projectId, () => props.companyId, () => props.token, selectedFolderId, canReadProjectFiles,
  () => hasAccess(selectedFolder.value, 1)], clearVersions)
watch([() => props.projectId, () => props.companyId, () => props.token], () => { publishedDrawings.value = undefined })
watch([canReadProjectFiles, () => hasAccess(selectedFolder.value, 1)], ([canRead, canView]) => {
  if (!canRead || !canView) {
    publishedDrawings.value = undefined
    mediaPreviewOpen.value = false
    clearMediaPreview()
  }
})
watch(() => !activeUpload.value || validUploadTarget(activeUpload.value), valid => {
  if (!valid) invalidateUpload()
})
watch([readScope, selectedFolderId, publishedDrawings, () => props.requestedFolder], ([scope, , release, request], [previous]) => {
  const sameScope = scope === previous
  if (!sameScope) clearReadScope()
  if (release || (request?.projectId === props.projectId && 'files' in request)) {
    filesRequest++
    loadingFiles.value = false
    return
  }
  // 受控目录仅显示图档。树上的普通文件计数沿用本次项目读取，进入文件目录或显式刷新时重新核对。
  void loadFiles(sameScope && documentFolder.value && fileIndexReady)
}, { immediate: true })
watch([selectedFolderId, includeDeleted, kindFilter, query, publishedDrawings], () => { selectedDocumentIds.value = []; selectedFileIds.value = [] })
onBeforeUnmount(() => { window.removeEventListener('pdm-authorization-changed', authorizationChanged); filesRequest++; countsRequest++; invalidateUpload(); clearVersions(); rejectMoveTarget?.('cancel'); clearMediaPreview() })
watch([() => props.requestedArchive, visibleFolders], ([archive, folders]) => {
  if (!archive || archive.projectId !== props.projectId || !folders.some(folder => folder.id === archive.folderId)) return
  emit('archiveLocated')
  void locateArchivedForm(archive.folderId, archive.fileId)
}, { immediate: true, flush: 'post' })

function hasAccess(folder: ProjectFolder | undefined, mask: number) { return Boolean(folder && (folder.effectiveAccess & mask) === mask) }
function canOperateFiles(action: keyof typeof fileOperationAccess, folder = selectedFolder.value) {
  const permissions = props.projectPermissions
  const generalAction = action === 'download' ? 'download' : 'write'
  return hasAccess(folder, fileOperationAccess[action]) && (permissions
    ? permissions.includes(`project.content.${generalAction}`) && permissions.includes(`project.file.${action}`)
    : projectAccess[generalAction].value)
}
function selectFolder(folder: ProjectFolder) { publishedDrawings.value = undefined; selectedFolderId.value = folder.id; query.value = ''; archivedFormFileId.value = '' }

async function locateArchivedForm(folderId: string, fileId: string) {
  const projectId = props.projectId
  selectedFolderId.value = folderId
  query.value = ''
  includeDeleted.value = false
  await nextTick()
  await loadFiles()
  if (props.projectId !== projectId || selectedFolderId.value !== folderId) return
  archivedFormFileId.value = fileId
  await nextTick()
  document.querySelector('[data-project-file-id="' + fileId + '"]')?.scrollIntoView({ block: 'nearest' })
}
const fileCounts = computed(() => {
  const result: Record<string, number> = {}
  projectFiles.value.forEach(file => { if (!file.deletedAt) result[file.folderId] = (result[file.folderId] ?? 0) + 1 })
  return result
})
function folderCount(folderId: string) { return (documentCounts.value?.[folderId] ?? 0) + (fileCounts.value[folderId] ?? 0) }
function kindLabel(kind: ManagedDocument['kind']) { return ({ Assembly: '装配体', Part: '零件', Drawing: '工程图' })[kind] }
function stateLabel(state: string | number) { return state === 'Released' || state === 2 ? '已发布' : state === 'InReview' || state === 1 ? '审批中' : state === 'Obsolete' || state === 3 ? '已作废' : '工作版' }
function formatSize(bytes = 0) { if (bytes < 1024) return `${bytes} B`; if (bytes < 1024 ** 2) return `${(bytes / 1024).toFixed(1)} KB`; if (bytes < 1024 ** 3) return `${(bytes / 1024 ** 2).toFixed(1)} MB`; return `${(bytes / 1024 ** 3).toFixed(2)} GB` }
function mediaKind(file: ProjectFile) { return /\.(png|jpe?g|gif|webp|bmp)$/i.test(file.fileName) ? 'image' : /\.(mp4|webm|ogv|mov)$/i.test(file.fileName) ? 'video' : null }
function isSpreadsheet(file: ProjectFile) { return /\.xlsx$/i.test(file.fileName) }
function canPreview(file: ProjectFile) {
  return !file.deletedAt && !file.currentVersion?.downloadOnly && hasAccess(selectedFolder.value, 1)
    && (isSpreadsheet(file) || Boolean(mediaKind(file)) || /\.(pdf|txt|csv|md)$/i.test(file.fileName))
}
function clearMediaPreview() {
  previewGeneration++
  previewText.value = ''
  if (mediaPreviewUrl.value) URL.revokeObjectURL(mediaPreviewUrl.value)
  mediaPreviewUrl.value = ''
  mediaPreviewFile.value = null
  mediaPreviewLoading.value = false
}
async function openMediaPreview(file: ProjectFile) {
  if (!canPreview(file)) return
  clearMediaPreview()
  const current = previewGeneration
  mediaPreviewFile.value = file
  mediaPreviewOpen.value = true
  if (isSpreadsheet(file)) return
  mediaPreviewLoading.value = true
  try {
    const blob = await readProjectFileContent(props.projectId, file.id, props.token, publishedDrawings.value ? file.currentVersion?.id : undefined)
    if (current !== previewGeneration) return
    if (/\.(txt|csv|md)$/i.test(file.fileName)) { const text = await blob.text(); if (current === previewGeneration) previewText.value = text }
    else mediaPreviewUrl.value = URL.createObjectURL(blob)
  } catch { if (current === previewGeneration) { ElMessage.error('文件预览加载失败，请稍后重试。'); mediaPreviewOpen.value = false } }
  finally { if (current === previewGeneration) mediaPreviewLoading.value = false }
}

async function loadFiles(reuseFileIndex = false, onError: (message: string) => void = ElMessage.error) {
  const run = ++filesRequest, projectId = props.projectId, token = props.token, folderId = selectedFolderId.value
  const companyId = props.companyId, readFileIndex = !reuseFileIndex && canReadProjectFiles.value
  if (!projectId || !folderId) { loadingFiles.value = false; fileIndexReady = false; projectFiles.value = []; catalogDocuments.value = []; recycledDocuments.value = []; return }
  if (!reuseFileIndex) fileIndexReady = false
  loadingFiles.value = true
  try {
    const [files, documents, recycled] = await Promise.all([
      reuseFileIndex ? projectFiles.value : readFileIndex ? listProjectFiles(projectId, undefined, includeDeleted.value, token) : [],
      loadFolderDocuments(projectId, folderId, token),
      documentFolder.value && props.canRecycleDocuments && includeDeleted.value ? listControlledDocumentRecycleBin(projectId, token) : [],
    ])
    if (run !== filesRequest || projectId !== props.projectId || token !== props.token || companyId !== props.companyId) return
    projectFiles.value = files; fileIndexReady = true; catalogDocuments.value = documents; recycledDocuments.value = recycled
    if (readFileIndex) window.dispatchEvent(new CustomEvent('pdm-tab-content-viewed', { detail: { projectId, tab: 'files', files, token, companyId } }))
  }
  catch (error) { if (run === filesRequest) onError(error instanceof Error ? userErrorMessage(error.message) : '项目文件加载失败，请刷新重试。') }
  finally { if (run === filesRequest) loadingFiles.value = false }
}

async function loadFolderDocuments(projectId: string, folderId: string, token: string) {
  if (!projectAccess.canViewTab('documents')) return []
  const generation = countsRequest
  const freshIndex = documentCounts.value === null
  if (freshIndex) {
    const pending = countsRead ?? readFolderDocumentIndex(projectId, token).then(index => {
      if (generation !== countsRequest || projectId !== props.projectId || token !== props.token) return
      documentCounts.value = index.documentCounts; legacyCatalog = index.legacyDocuments
    })
    countsRead = pending
    try { await pending } finally { if (countsRead === pending) countsRead = undefined }
  }
  if (generation !== countsRequest || projectId !== props.projectId || token !== props.token || folderId !== selectedFolderId.value) return []
  if (!documentFolder.value || (freshIndex && !documentCounts.value?.[folderId])) return []
  return legacyCatalog ?? readFolderDocuments(projectId, folderId, token)
}

function uploadTarget(): UploadTarget | undefined {
  const folder = selectedFolder.value
  if (!folder || !canUploadSelectedFolder.value) return
  return { projectId: props.projectId, companyId: props.companyId, token: props.token, folderId: folder.id, folderName: folder.name,
    electricalProjectId: folder.canUploadElectricalDrawings ? folder.rootProjectId : undefined }
}
function validUploadTarget(target: UploadTarget) {
  const folder = visibleFolders.value.find(item => item.id === target.folderId)
  return target.projectId === props.projectId && target.companyId === props.companyId && target.token === props.token
    && (target.electricalProjectId
      ? folder?.canUploadElectricalDrawings === true && folder.rootProjectId === target.electricalProjectId
      : folder?.purpose === 'Standard' && canOperateFiles('upload', folder))
}
function chooseFiles() {
  if (activeUpload.value) return
  pickerTarget = uploadTarget()
  if (pickerTarget) uploadInput.value?.click()
}
async function handleFiles(event: Event) {
  const input = event.target as HTMLInputElement
  const selected = [...(input.files ?? [])]
  input.value = ''
  const target = pickerTarget === undefined ? uploadTarget() : pickerTarget
  pickerTarget = undefined
  if (!selected.length || activeUpload.value || !target || !validUploadTarget(target)) return
  const batch = { ...target, controller: new AbortController() }
  activeUpload.value = batch
  const current = () => activeUpload.value === batch && validUploadTarget(batch)
  const { signal } = batch.controller
  const usedNames = new Set(projectFiles.value
    .filter(item => !item.deletedAt && item.folderId === batch.folderId)
    .map(item => normalizedFileName(item.fileName)))
  let attempted = false, uploaded = 0
  const failures: string[] = []
  try {
    for (const [index, originalFile] of selected.entries()) {
      if (!current() || signal.aborted) break
      let file = originalFile
      if (usedNames.has(normalizedFileName(file.name))) {
        const renamedFile = fileWithDateSuffix(file, usedNames)
        try { await ElMessageBox.confirm(`“${batch.folderName}”中已存在“${file.name}”，将保存为“${renamedFile.name}”，原文件不会被覆盖。`, '检测到同名文件', { confirmButtonText: '按新名称上传', cancelButtonText: '跳过' }) }
        catch { continue }
        if (!current() || signal.aborted) break
        file = renamedFile
      }
      attempted = true
      uploadingName.value = `${index + 1}/${selected.length} · ${batch.folderName} · ${file.name}`
      uploadProgress.value = 0
      try {
        await uploadProjectFile(batch.electricalProjectId ?? batch.projectId, batch.folderId, file, batch.token, '', value => {
          if (activeUpload.value === batch && !signal.aborted) uploadProgress.value = value
        }, signal, Boolean(batch.electricalProjectId))
        uploaded++
        usedNames.add(normalizedFileName(file.name))
      } catch (error) {
        if (signal.aborted) break
        const reason = error instanceof Error ? userErrorMessage(error.message) : '请检查文件后重试。'
        failures.push(`${file.name} · ${reason}`)
        if (error && typeof error === 'object' && 'status' in error && (error.status === 401 || error.status === 403)) break
      }
    }
    // 一个批次仅核对一次正式清单，包括提交回执丢失和部分成功后取消的情形。
    if (!current() || !attempted) return
    let refreshError = ''
    await loadFiles(false, message => { refreshError = message })
    if (!current()) return
    const summary = `${signal.aborted ? '已停止本批上传。' : ''}已上传 ${uploaded}/${selected.length} 个文件至“${batch.folderName}”。`
    const failureDetails = failures.length ? `以下文件未确认成功：${failures.join('；')}。` : ''
    if (refreshError) ElMessage.warning(`${summary}${failureDetails}文件清单刷新失败，请重新进入原目录核对后再上传。${refreshError}`)
    else if (failures.length) ElMessage.error(summary + failureDetails)
    else if (signal.aborted) ElMessage.info(`${summary}请在原目录核对结果。`)
    else ElMessage.success(summary)
  } finally {
    if (activeUpload.value === batch) resetUpload()
  }
}
function cancelUpload() { activeUpload.value?.controller.abort(); ElMessage.info('正在取消本批上传') }

async function newFolder() {
  if (!selectedFolder.value) return
  try { const { value } = await ElMessageBox.prompt('请输入新文件夹名称', '新建文件夹', { inputPattern: /\S+/, inputErrorMessage: '文件夹名称不能为空' }); await createProjectFolder(props.projectId, selectedFolder.value.id, value, props.token); await props.onReload(); ElMessage.success('文件夹已创建') }
  catch (error) { if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '新建文件夹失败') }
}
async function renameFolderEntry() {
  const folder = selectedFolder.value; if (!folder) return
  try { const { value } = await ElMessageBox.prompt('请输入新名称', '重命名文件夹', { inputValue: folder.name }); await renameProjectFolder(props.projectId, folder.id, value, props.token); await props.onReload(); ElMessage.success('文件夹已重命名') }
  catch (error) { if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '重命名失败') }
}
async function selectTarget(title: string, excludedIds: string[]) {
  const excluded = new Set(excludedIds)
  const options = standardTargets.value.filter(item => !excluded.has(item.id))
  if (!options.length) throw new Error('没有可用的目标目录')
  rejectMoveTarget?.('cancel')
  moveTargetTitle.value = title
  moveTargetId.value = ''
  moveExcludedIds.value = excludedIds
  moveTargetOpen.value = true
  return await new Promise<string>((resolve, reject) => { resolveMoveTarget = resolve; rejectMoveTarget = reject })
}
function selectMoveTarget(folder: MoveFolderTreeNode) { if (!folder.disabled) moveTargetId.value = folder.id }
function confirmMoveTarget() {
  if (!moveTargetId.value || !resolveMoveTarget) return
  const resolve = resolveMoveTarget
  resolveMoveTarget = null; rejectMoveTarget = null
  moveTargetOpen.value = false
  resolve(moveTargetId.value)
}
function cancelMoveTarget() {
  const reject = rejectMoveTarget
  resolveMoveTarget = null; rejectMoveTarget = null
  reject?.('cancel')
}
function folderMoveExcludedIds(folderId: string) {
  const excluded = new Set([folderId])
  let changed = true
  while (changed) {
    changed = false
    for (const folder of props.folders) {
      if (folder.parentFolderId && excluded.has(folder.parentFolderId) && !excluded.has(folder.id)) { excluded.add(folder.id); changed = true }
    }
  }
  return [...excluded]
}
async function moveFolderEntry() {
  const folder = selectedFolder.value; if (!folder) return
  try { await moveProjectFolder(props.projectId, folder.id, await selectTarget('移动文件夹', folderMoveExcludedIds(folder.id)), props.token); await props.onReload(); ElMessage.success('文件夹已移动') }
  catch (error) { if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '移动失败') }
}
async function removeFolder() {
  const folder = selectedFolder.value; if (!folder) return
  try { await ElMessageBox.confirm(`仅空文件夹可以删除。确认删除“${folder.name}”？`, '删除文件夹', { type: 'warning' }); await deleteProjectFolder(props.projectId, folder.id, props.token); selectedFolderId.value = ''; await props.onReload(); ElMessage.success('空文件夹已删除') }
  catch (error) { if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '删除失败') }
}
async function renameFileEntry(file: ProjectFile) {
  try { const { value } = await ElMessageBox.prompt('请输入新文件名（含扩展名）', '重命名文件', { inputValue: file.fileName }); await renameProjectFile(props.projectId, file.id, value, props.token); await loadFiles(); ElMessage.success('文件已重命名') }
  catch (error) { if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '重命名失败') }
}
async function editFileDescription(file: ProjectFile) {
  editingFileDescriptionId.value = file.id
  fileDescriptionDraft.value = file.description ?? ''
  await nextTick()
}
function cancelFileDescriptionEdit() {
  if (savingFileDescriptionId.value) return
  editingFileDescriptionId.value = ''
  fileDescriptionDraft.value = ''
}
async function saveFileDescription(file: ProjectFile) {
  if (editingFileDescriptionId.value !== file.id || savingFileDescriptionId.value) return
  if (!canOperateFiles('description')) { cancelFileDescriptionEdit(); return }
  const description = fileDescriptionDraft.value.trim()
  if (description === (file.description ?? '').trim()) { cancelFileDescriptionEdit(); return }
  if (description.length > 500) { ElMessage.error('说明不能超过500个字符'); return }
  savingFileDescriptionId.value = file.id
  try {
    await updateProjectFileDescription(props.projectId, file.id, description, props.token)
    projectFiles.value = projectFiles.value.map(item => item.id === file.id ? { ...item, description } : item)
    editingFileDescriptionId.value = ''
    fileDescriptionDraft.value = ''
    ElMessage.success('文件说明已保存')
  } catch (error) { ElMessage.error(error instanceof Error ? error.message : '文件说明保存失败') }
  finally { savingFileDescriptionId.value = '' }
}
async function moveFileEntry(file: ProjectFile) {
  try { await moveProjectFile(props.projectId, file.id, await selectTarget('移动文件', [file.folderId]), props.token); await loadFiles(); ElMessage.success('文件已移动') }
  catch (error) { if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '移动失败') }
}
async function removeFile(file: ProjectFile) {
  try { await ElMessageBox.confirm(`确认将“${file.fileName}”移入回收站？历史版本会保留。`, '删除文件', { type: 'warning' }); await deleteProjectFile(props.projectId, file.id, props.token); await loadFiles(); ElMessage.success('文件已移入回收站') }
  catch (error) { if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '删除失败') }
}
async function restoreFile(file: ProjectFile) { try { await restoreProjectFile(props.projectId, file.id, props.token); await loadFiles(); ElMessage.success('文件已恢复') } catch (error) { ElMessage.error(error instanceof Error ? error.message : '恢复失败') } }
async function prepareDocumentRecycle(document: ManagedDocument) {
  recycleLoading.value = true
  try {
    recycleReadiness.value = await getControlledDocumentRecycleReadiness(props.projectId, document.id, props.token)
    recycleReason.value = ''
    recycleConfirmation.value = ''
    recycleOpen.value = true
  } catch (error) { ElMessage.error(error instanceof Error ? error.message : '删除检查失败') }
  finally { recycleLoading.value = false }
}
async function confirmDocumentRecycle() {
  const readiness = recycleReadiness.value
  if (!readiness || !readiness.canRecycle || !recycleReason.value.trim() || !recycleConfirmation.value.trim()) return
  recycleLoading.value = true
  try {
    await recycleControlledDocument(props.projectId, readiness.document.id, readiness.document.rowVersion ?? 1, recycleReason.value.trim(), recycleConfirmation.value.trim(), props.token)
    recycleOpen.value = false
    await props.onReload()
    await loadFiles()
    ElMessage.success('受控图档已移入回收站，30天内可恢复')
  } catch (error) { ElMessage.error(error instanceof Error ? error.message : '删除失败') }
  finally { recycleLoading.value = false }
}
async function restoreDocument(document: ManagedDocument) {
  try {
    await ElMessageBox.confirm(`确认恢复“${document.drawingNumber}”？`, '恢复受控图档', { type: 'warning' })
    await restoreControlledDocument(props.projectId, document.id, document.rowVersion ?? 1, props.token)
    await props.onReload()
    await loadFiles()
    ElMessage.success('受控图档已恢复')
  } catch (error) { if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '恢复失败') }
}
function toggleDisplayedDocuments(checked: boolean) {
  selectedDocumentIds.value = checked ? selectableDocuments.value.map(document => document.id) : []
}
function toggleDocument(documentId: string, checked: boolean) {
  selectedDocumentIds.value = checked
    ? [...new Set([...selectedDocumentIds.value, documentId])]
    : selectedDocumentIds.value.filter(id => id !== documentId)
}
function toggleDisplayedFiles(checked: boolean) { selectedFileIds.value = checked ? selectableFiles.value.map(file => file.id) : [] }
function toggleFile(fileId: string, checked: boolean) {
  selectedFileIds.value = checked ? [...new Set([...selectedFileIds.value, fileId])] : selectedFileIds.value.filter(id => id !== fileId)
}
async function downloadSelectedFiles() {
  if (!selectedFiles.value.length) return
  fileBatchLoading.value = true
  try {
    for (const file of selectedFiles.value) await download(file)
    ElMessage.success(`已开始下载 ${selectedFiles.value.length} 个文件`)
  } catch (error) { ElMessage.error(error instanceof Error ? error.message : '批量下载失败') }
  finally { fileBatchLoading.value = false }
}
async function moveSelectedFiles() {
  const files = selectedFiles.value
  if (!files.length) return
  try {
    const targetFolderId = await selectTarget('移动选中文件', [...new Set(files.map(file => file.folderId))])
    fileBatchLoading.value = true
    await Promise.all(files.map(file => moveProjectFile(props.projectId, file.id, targetFolderId, props.token)))
    selectedFileIds.value = []
    await loadFiles()
    ElMessage.success(`已移动 ${files.length} 个文件`)
  } catch (error) { if (error !== 'cancel') ElMessage.error(error instanceof Error ? error.message : '批量移动失败') }
  finally { fileBatchLoading.value = false }
}
async function removeSelectedFiles() {
  const files = selectedFiles.value
  if (!files.length) return
  try {
    await ElMessageBox.confirm(`确定将选中的 ${files.length} 个文件移入回收站吗？`, '批量删除文件', { type: 'warning', confirmButtonText: '移入回收站', cancelButtonText: '取消' })
    fileBatchLoading.value = true
    await Promise.all(files.map(file => deleteProjectFile(props.projectId, file.id, props.token)))
    selectedFileIds.value = []
    await loadFiles()
    ElMessage.success(`已将 ${files.length} 个文件移入回收站`)
  } catch (error) { if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '批量删除失败') }
  finally { fileBatchLoading.value = false }
}
function openBatchRecycle() {
  if (!selectedDocumentIds.value.length) return
  batchRecycleReason.value = ''
  batchRecycleOpen.value = true
}
async function confirmBatchRecycle() {
  const selected = catalogDocuments.value.filter(document => selectedDocumentIds.value.includes(document.id) && !document.deletedAt)
  if (!selected.length || !batchRecycleReason.value.trim()) return
  recycleLoading.value = true
  try {
    const result = await recycleControlledDocumentsBatch(props.projectId, selected.map(document => ({ documentId: document.id, expectedRowVersion: document.rowVersion ?? 1 })), batchRecycleReason.value.trim(), props.token)
    batchRecycleOpen.value = false
    await props.onReload()
    await loadFiles()
    selectedDocumentIds.value = result.failures.map(item => item.documentId)
    if (result.failures.length) {
      const drawingNumbers = new Map(selected.map(document => [document.id, document.drawingNumber]))
      await ElMessageBox.alert(result.failures.map(item => `${drawingNumbers.get(item.documentId) ?? item.documentId}：${item.reason}`).join('\n'), '部分图档未处理', {
        type: 'warning', confirmButtonText: '知道了', dangerouslyUseHTMLString: false,
      })
    } else ElMessage.success(`已将 ${result.recycledDocumentIds.length} 项受控图档移入回收站，30天内可恢复`)
  } catch (error) { ElMessage.error(error instanceof Error ? error.message : '批量删除失败') }
  finally { recycleLoading.value = false }
}
async function download(file: ProjectFile, versionId = publishedDrawings.value ? file.currentVersion?.id : undefined, preview = false) { if (!canOperateFiles('download')) return; try { await downloadProjectFile(props.projectId, file, props.token, versionId, preview) } catch (error) { ElMessage.error(error instanceof Error ? error.message : '文件读取失败') } }
async function openVersions(file: ProjectFile) {
  const request = ++versionRequest
  try {
    const rows = await listProjectFileVersions(props.projectId, file.id, props.token)
    if (request !== versionRequest || file.folderId !== selectedFolderId.value) return
    versionFile.value = file
    versions.value = rows
    versionOpen.value = true
  } catch (error) {
    if (request === versionRequest) ElMessage.error(error instanceof Error ? error.message : '版本历史加载失败，请刷新重试。')
  }
}

function openPermissions() { if (!selectedFolder.value) return; permissionRows.value = selectedFolder.value.permissions.map(item => ({ ...item })); permissionOpen.value = true }
function addPermission() { permissionRows.value.push({ principalType: 'Role', principalKey: props.roles[0]?.role ?? '', access: 3 }) }
function accessValues(rule: FolderPermissionRule) { return accessOptions.filter(item => (rule.access & item.value) === item.value).map(item => item.value) }
function setAccess(rule: FolderPermissionRule, values: number[]) { rule.access = values.reduce((mask, value) => mask | value, 0) }
async function savePermissions() { if (!selectedFolder.value) return; try { await props.onUpdatePermissions(selectedFolder.value.id, permissionRows.value); permissionOpen.value = false; ElMessage.success('目录权限已保存') } catch (error) { ElMessage.error(error instanceof Error ? error.message : '目录权限保存失败') } }
</script>

<template>
  <section class="pdm-file-library" aria-label="项目文件夹" :aria-busy="loadingFiles">
    <aside class="pdm-panel pdm-folder-pane" data-pdm-native-scroll>
      <el-tree :data="treeData" node-key="id" :current-node-key="selectedFolderId" :default-expanded-keys="expandedFolderKeys" :auto-expand-parent="false" highlight-current @node-click="selectFolder" @node-expand="expandFolder" @node-collapse="collapseFolder">
        <template #default="{ data }"><span class="pdm-folder-node"><span class="pdm-folder-node__icon" :class="{ 'is-populated': folderCount(data.id) > 0 }"><Folder :size="15" /></span><span>{{ data.name }}</span><small v-if="folderCount(data.id)">{{ folderCount(data.id) }}</small></span></template>
      </el-tree>
    </aside>
    <section class="pdm-panel pdm-folder-content">
      <header class="pdm-folder-toolbar">
        <div><div class="pdm-breadcrumb">项目文件 <span>/</span> {{ selectedFolder?.name || '请选择目录' }}</div><h2>{{ selectedFolder?.name || '项目文件库' }}</h2><p v-if="releaseFolder">按发布范围自动汇总的发布成品（受控BOM、STEP/PDF等），网页只读。</p><p v-else-if="!fileFolder && selectedFolder">该目录由图档或发布流程受控，网页不维护普通文件。</p></div>
        <div class="pdm-file-actions" v-if="selectedFolder">
          <ProjectFileForms v-if="formPermissions?.length" :project-id="projectId" :token="token" :permissions="formPermissions" @archived="locateArchivedForm" />
          <button v-if="documentFolder && canRecycleDocuments" type="button" class="pdm-secondary-action" :disabled="pending || recycleLoading" @click="archiveRecycleOpen = true">按存档批次回收 / 恢复</button>
          <button v-if="documentFolder && canRecycleDocuments" type="button" class="pdm-danger-action" :disabled="recycleLoading || selectedDocumentIds.length === 0" @click="openBatchRecycle"><Trash2 :size="15" />批量移入回收站（{{ selectedDocumentIds.length }}）</button>
          <button v-if="canUploadSelectedFolder" type="button" class="pdm-primary-action" :disabled="Boolean(activeUpload)" @click="chooseFiles"><Upload :size="15" />{{ electricalFolder ? '上传图纸' : '上传文件' }}</button>
          <button v-if="businessFolder && canOperateFiles('create')" type="button" class="pdm-secondary-action" @click="newFolder"><FolderPlus :size="15" />新建文件夹</button>
          <el-dropdown v-if="businessFolder && !selectedFolder.isSystem && (canOperateFiles('edit') || canOperateFiles('move') || canOperateFiles('delete'))"><button type="button" class="pdm-secondary-action">文件夹操作</button><template #dropdown><el-dropdown-menu><el-dropdown-item v-if="canOperateFiles('edit')" @click="renameFolderEntry">重命名</el-dropdown-item><el-dropdown-item v-if="canOperateFiles('move')" @click="moveFolderEntry">移动</el-dropdown-item><el-dropdown-item v-if="canOperateFiles('delete')" divided @click="removeFolder">删除空文件夹</el-dropdown-item></el-dropdown-menu></template></el-dropdown>
          <button v-if="administrator" type="button" class="pdm-secondary-action" @click="openPermissions"><ShieldCheck :size="15" />目录权限</button>
          <input ref="uploadInput" type="file" multiple hidden @change="handleFiles">
        </div>
      </header>
      <div v-if="uploadingName" class="pdm-upload-strip"><span :title="uploadingName">正在上传 {{ uploadingName }}</span><el-progress :percentage="uploadProgress" /><button type="button" class="pdm-icon-action" aria-label="取消上传" title="取消本批上传" @click="cancelUpload"><X :size="15" /></button></div>
      <div class="pdm-file-filters">
        <div v-if="publishedDrawings" class="pdm-file-batch-actions" role="region" aria-label="本次发布图纸">
          <strong>{{ publishedDrawings.releaseNumber }}</strong>
          <span>{{ publishedDrawings.files.length }} 份图纸</span>
          <button type="button" class="pdm-secondary-action" @click="publishedDrawings = undefined; query = ''">查看全部</button>
        </div>
        <div v-if="documentFolder" class="pdm-document-filters" role="tablist" aria-label="项目图档类型筛选"><button type="button" role="tab" :aria-selected="kindFilter === 'all'" @click="kindFilter = 'all'">全部<small>{{ folderDocuments.length }}</small></button><button type="button" role="tab" :aria-selected="kindFilter === 'model'" @click="kindFilter = 'model'">3D结构<small>{{ modelDocumentCount }}</small></button><button type="button" role="tab" :aria-selected="kindFilter === 'drawing'" @click="kindFilter = 'drawing'">2D图纸<small>{{ drawingDocumentCount }}</small></button></div>
        <div v-if="fileFolder && selectedFiles.length" class="pdm-file-batch-actions"><span>已选 {{ selectedFiles.length }} 项</span><button v-if="canOperateFiles('download')" type="button" class="pdm-secondary-action" :disabled="fileBatchLoading" @click="downloadSelectedFiles"><Download :size="15" />批量下载</button><button v-if="businessFolder && canOperateFiles('relocate')" type="button" class="pdm-secondary-action" :disabled="fileBatchLoading" @click="moveSelectedFiles"><Folder :size="15" />批量移动</button><button v-if="businessFolder && canOperateFiles('recycle')" type="button" class="pdm-danger-action" :disabled="fileBatchLoading" @click="removeSelectedFiles"><Trash2 :size="15" />批量删除</button></div>
        <el-checkbox v-if="(businessFolder && hasAccess(selectedFolder, 16)) || (documentFolder && canRecycleDocuments)" v-model="includeDeleted">显示回收站</el-checkbox>
        <label class="pdm-inline-search"><SearchField><input v-model="query" type="search" aria-label="搜索项目文件" :placeholder="businessFolder ? '搜索文件名或上传人' : releaseFolder ? '搜索发布成品文件名' : '搜索图号、名称或文件名'"></SearchField></label>
      </div>
      <section v-if="displayedChildFolders.length" class="pdm-folder-children" aria-label="当前目录的子文件夹">
        <header><span>名称</span><span>类型</span><span>包含</span></header>
        <button v-for="folder in displayedChildFolders" :key="folder.id" type="button" class="pdm-folder-child" :aria-label="`进入文件夹 ${folder.name}`" @click="selectFolder(folder)"><span><Folder :size="17" />{{ folder.name }}</span><small>文件夹</small><small>{{ folderCount(folder.id) ? `${folderCount(folder.id)} 个项目` : '空文件夹' }}</small></button>
      </section>
      <div v-if="fileFolder && canReadProjectFiles && displayedFiles.length" v-loading="loadingFiles" class="pdm-file-table-wrap">
        <table class="pdm-file-detail-table pdm-folder-file-list" :aria-label="electricalFolder ? '上传的电气图纸' : '项目资料文件'"><colgroup><col class="pdm-file-column-select"><col class="pdm-project-file-column-name"><col class="pdm-project-file-column-description"><col class="pdm-project-file-column-version"><col class="pdm-project-file-column-size"><col class="pdm-project-file-column-uploader"><col class="pdm-project-file-column-updated"><col class="pdm-project-file-column-actions"></colgroup><thead><tr><th><input type="checkbox" aria-label="选择当前列表全部项目文件" :checked="allDisplayedFilesSelected" :disabled="selectableFiles.length === 0" @change="toggleDisplayedFiles(($event.target as HTMLInputElement).checked)"></th><th>文件名</th><th>说明</th><th>版本</th><th>大小</th><th>上传人</th><th>更新时间</th><th>操作</th></tr></thead><tbody><tr v-for="item in displayedFiles" :key="item.id" :data-project-file-id="item.id" :class="{ 'is-deleted': item.deletedAt, 'is-form-archived': item.id === archivedFormFileId }">
          <td><input v-if="!item.deletedAt" type="checkbox" :aria-label="`选择 ${item.fileName}`" :checked="selectedFileIds.includes(item.id)" @change="toggleFile(item.id, ($event.target as HTMLInputElement).checked)"></td><td><button v-if="canPreview(item)" type="button" class="pdm-file-name pdm-file-name--preview" :title="`${mediaKind(item) ? '预览播放' : '预览'} ${item.fileName}`" @click="openMediaPreview(item)"><File :size="15" />{{ item.fileName }}</button><span v-else class="pdm-file-name" :title="item.fileName"><File :size="15" />{{ item.fileName }}</span><small v-if="item.deletedAt" class="pdm-deleted-badge">回收站</small></td><td><input v-if="editingFileDescriptionId === item.id" v-model="fileDescriptionDraft" class="pdm-file-description-input" :aria-label="`编辑 ${item.fileName} 的说明`" maxlength="500" placeholder="请输入说明" :disabled="savingFileDescriptionId === item.id" @keydown.enter.prevent="saveFileDescription(item)" @keydown.esc.prevent="cancelFileDescriptionEdit" @blur="saveFileDescription(item)"><button v-else-if="businessFolder && !item.deletedAt && canOperateFiles('description')" type="button" class="pdm-file-description" :aria-label="`编辑 ${item.fileName} 的说明`" :title="item.description || '点击填写说明'" @click="editFileDescription(item)">{{ item.description || '点击填写说明' }}</button><span v-else class="pdm-file-description" :title="item.description || ''">{{ item.description || '—' }}</span></td><td>V{{ item.currentVersion?.versionNumber ?? 0 }}</td><td>{{ formatSize(item.currentVersion?.fileLength) }}</td><td><PersonName :name="displayUserName(item.currentVersion?.uploadedBy)" /></td><td>{{ new Date(item.updatedAt).toLocaleString() }}</td>
          <td><div class="pdm-row-actions"><button v-if="canPreview(item)" type="button" :title="mediaKind(item) ? '预览播放' : '预览'" @click="openMediaPreview(item)"><Eye :size="14" /></button><button v-if="!item.deletedAt && canOperateFiles('download')" type="button" title="下载" @click="download(item)"><Download :size="14" /></button><button v-if="!item.deletedAt && hasAccess(selectedFolder, 1)" type="button" title="版本历史" @click="openVersions(item)"><History :size="14" /></button><button v-if="!item.deletedAt && businessFolder && canOperateFiles('rename')" type="button" title="重命名" @click="renameFileEntry(item)"><Pencil :size="14" /></button><button v-if="!item.deletedAt && businessFolder && canOperateFiles('relocate')" type="button" title="移动" @click="moveFileEntry(item)"><Folder :size="14" /></button><button v-if="!item.deletedAt && businessFolder && canOperateFiles('recycle')" type="button" title="删除" @click="removeFile(item)"><Trash2 :size="14" /></button><button v-if="item.deletedAt && businessFolder && canOperateFiles('restore')" type="button" title="恢复" @click="restoreFile(item)"><RotateCcw :size="14" /></button></div></td>
        </tr></tbody></table>
      </div>
      <div v-if="documentFolder && displayedDocuments.length" class="pdm-file-table-wrap"><table class="pdm-file-detail-table pdm-folder-file-list" aria-label="受控图档"><colgroup><col class="pdm-file-column-select"><col class="pdm-file-column-number"><col class="pdm-file-column-name"><col class="pdm-file-column-kind"><col class="pdm-file-column-revision"><col class="pdm-file-column-state"><col class="pdm-file-column-editor"><col class="pdm-file-column-updated"><col v-if="canRecycleDocuments" class="pdm-file-column-actions"></colgroup><thead><tr><th><input type="checkbox" aria-label="选择当前列表全部受控图档" :checked="allDisplayedDocumentsSelected" :disabled="selectableDocuments.length === 0" @change="toggleDisplayedDocuments(($event.target as HTMLInputElement).checked)"></th><th>图号</th><th>名称</th><th>类型</th><th>版本</th><th>状态</th><th>编辑人</th><th>更新时间</th><th v-if="canRecycleDocuments">操作</th></tr></thead><tbody><tr v-for="document in displayedDocuments" :key="document.id" :class="{ 'is-deleted': document.deletedAt }"><td><input v-if="!document.deletedAt" type="checkbox" :aria-label="`选择 ${document.drawingNumber}`" :checked="selectedDocumentIds.includes(document.id)" @change="toggleDocument(document.id, ($event.target as HTMLInputElement).checked)"></td><td><span class="pdm-file-name"><File :size="15" />{{ document.drawingNumber }}</span><small v-if="document.deletedAt" class="pdm-deleted-badge">回收站</small></td><td>{{ document.name }}</td><td>{{ kindLabel(document.kind) }}</td><td>{{ document.revision }}</td><td>{{ document.deletedAt ? '待清理' : stateLabel(document.state) }}</td><td>{{ document.deletedAt ? displayUserName(document.deletedBy) : displayUserName(document.checkedOutBy) }}</td><td>{{ document.updatedAt ? new Date(document.updatedAt).toLocaleString() : '—' }}</td><td v-if="canRecycleDocuments"><div class="pdm-row-actions"><button v-if="!document.deletedAt" type="button" :title="stateLabel(document.state) === '已发布' ? '已发布图档仅允许作废' : '删除前检查'" :disabled="recycleLoading" @click="prepareDocumentRecycle(document)"><Trash2 :size="14" /></button><button v-else type="button" title="恢复" :disabled="recycleLoading" @click="restoreDocument(document)"><RotateCcw :size="14" /></button></div></td></tr></tbody></table></div>
      <div v-if="!displayedChildFolders.length && !(fileFolder && canReadProjectFiles && displayedFiles.length) && !(documentFolder && displayedDocuments.length)" class="pdm-folder-empty" v-loading="loadingFiles"><FolderCog :size="34" /><strong>{{ query ? '没有匹配的文件或文件夹' : includeDeleted ? '此目录及回收站暂无文件' : '此目录暂无文件' }}</strong><span v-if="businessFolder && canOperateFiles('upload')">可上传项目资料，或在此目录下新建子文件夹。</span><span v-else-if="businessFolder">当前账号可查看该目录，但没有上传权限。</span><span v-else-if="electricalFolder && canUploadSelectedFolder">可在此目录上传电气图纸。</span><span v-else-if="electricalFolder">当前账号可查看已上传的电气图纸。</span><span v-else-if="releaseFolder">本发布范围还没有发布成品，发布流程完成后会自动汇总到这里。</span><span v-else>受控图档由SolidWorks存档，发布文件由审批发布流程生成。</span></div>
    </section>
  </section>
  <el-dialog v-model="mediaPreviewOpen" :title="mediaPreviewFile?.fileName || '文件预览'" width="min(1440px, calc(100vw - 24px))" class="pdm-media-preview-dialog" append-to-body destroy-on-close @close="clearMediaPreview">
    <section class="pdm-project-file-preview" aria-label="项目文件预览">
      <ProjectSpreadsheetPreview v-if="mediaPreviewFile && isSpreadsheet(mediaPreviewFile)" :project-id="projectId"
        :file-id="mediaPreviewFile.id" :token="token" :expected-version-id="mediaPreviewFile.currentVersion?.id"
        :version-id="publishedDrawings ? mediaPreviewFile.currentVersion?.id : undefined" />
      <p v-else-if="mediaPreviewLoading" role="status">正在读取文件…</p>
      <PdfDrawingViewer v-else-if="mediaPreviewFile && /\.pdf$/i.test(mediaPreviewFile.fileName)" :url="mediaPreviewUrl" fill-height />
      <div v-else-if="mediaPreviewFile && mediaKind(mediaPreviewFile)" class="pdm-media-preview-stage"><img v-if="mediaKind(mediaPreviewFile) === 'image'" :src="mediaPreviewUrl" :alt="mediaPreviewFile.fileName"><video v-else :src="mediaPreviewUrl" controls preload="metadata">当前浏览器不支持此视频格式。</video></div>
      <pre v-else class="pdm-project-file-text">{{ previewText }}</pre>
    </section>
  </el-dialog>
  <el-dialog v-model="moveTargetOpen" :title="moveTargetTitle" width="520px" class="pdm-move-folder-dialog" modal-class="pdm-move-folder-overlay" @closed="cancelMoveTarget">
    <p class="pdm-dialog-help">请选择目标文件夹。灰色目录不可作为移动目标。</p>
    <el-tree class="pdm-move-folder-tree" :data="moveTargetTreeData" node-key="id" :current-node-key="moveTargetId" default-expand-all highlight-current @current-change="selectMoveTarget">
      <template #default="{ data }"><span class="pdm-folder-node" :class="{ 'is-move-disabled': data.disabled }"><Folder :size="15" /><span>{{ data.name }}</span></span></template>
    </el-tree>
    <template #footer><button type="button" class="pdm-secondary-action" @click="moveTargetOpen=false">取消</button><button type="button" class="pdm-primary-action" :disabled="!moveTargetId" @click="confirmMoveTarget">确定</button></template>
  </el-dialog>
  <el-dialog v-model="versionOpen" :title="`版本历史 · ${versionFile?.fileName ?? ''}`" width="720px"><el-table :data="versions"><el-table-column prop="versionNumber" label="版本" width="80"><template #default="scope">V{{ scope.row.versionNumber }}</template></el-table-column><el-table-column prop="fileName" label="原始文件名" /><el-table-column label="大小" width="100"><template #default="scope">{{ formatSize(scope.row.fileLength) }}</template></el-table-column><el-table-column label="上传人" width="100"><template #default="scope"><PersonName :name="displayUserName(scope.row.uploadedBy)" /></template></el-table-column><el-table-column label="上传时间" width="170"><template #default="scope">{{ new Date(scope.row.uploadedAt).toLocaleString() }}</template></el-table-column><el-table-column label="操作" width="70"><template #default="scope"><button v-if="canOperateFiles('download')" class="pdm-icon-action" type="button" title="下载该版本" @click="versionFile && download(versionFile, scope.row.id)"><Download :size="14" /></button></template></el-table-column></el-table></el-dialog>
  <ArchiveRecycleDialog v-if="canRecycleDocuments" v-model:open="archiveRecycleOpen" :project-id="projectId" :token="token" :on-reload="async () => { await onReload(); await loadFiles() }" />
  <el-dialog v-model="recycleOpen" title="删除受控图档" width="620px" class="pdm-document-recycle-dialog">
    <template v-if="recycleReadiness">
      <div class="pdm-recycle-summary"><strong>{{ recycleReadiness.document.drawingNumber }} · {{ recycleReadiness.document.name }}</strong><span>{{ recycleReadiness.storedVersionCount }} 个历史版本 · 进入回收站后30天内可恢复</span></div>
      <el-alert v-if="!recycleReadiness.canRecycle" title="当前不能删除" type="error" :closable="false"><ul><li v-for="blocker in recycleReadiness.blockers" :key="blocker">{{ blocker }}</li></ul></el-alert>
      <template v-else>
        <label class="pdm-recycle-field"><span>删除原因 <b>*</b></span><el-input v-model="recycleReason" type="textarea" :rows="3" maxlength="500" show-word-limit placeholder="请填写可审计的删除原因" /></label>
        <label class="pdm-recycle-field"><span>确认图号或文件名 <b>*</b></span><el-input v-model="recycleConfirmation" :placeholder="`输入 ${recycleReadiness.document.drawingNumber} 或完整文件名`" /></label>
        <p class="pdm-dialog-help">系统不会覆盖或立即删除历史版本文件；30天后关闭恢复入口，并保留审计记录。</p>
      </template>
    </template>
    <template #footer><button type="button" class="pdm-secondary-action" @click="recycleOpen=false">取消</button><button v-if="recycleReadiness?.canRecycle" type="button" class="pdm-danger-action" :disabled="recycleLoading || !recycleReason.trim() || !recycleConfirmation.trim()" @click="confirmDocumentRecycle">移入回收站</button></template>
  </el-dialog>
  <el-dialog v-model="batchRecycleOpen" title="批量移入受控图档回收站" width="620px" class="pdm-document-recycle-dialog">
    <el-alert title="系统会逐项执行服务端安全检查" type="warning" :closable="false" description="已发布、审批中、已签出或仍被引用的图档不会删除；其他可删除项会进入30天回收站。" />
    <div class="pdm-recycle-summary"><strong>已选择 {{ selectedDocumentIds.length }} 项受控图档</strong><span>允许部分成功，失败项会保留并返回具体原因。</span></div>
    <label class="pdm-recycle-field"><span>删除原因 <b>*</b></span><el-input v-model="batchRecycleReason" type="textarea" :rows="3" maxlength="500" show-word-limit placeholder="请填写本次批量删除的可审计原因" /></label>
    <template #footer><button type="button" class="pdm-secondary-action" @click="batchRecycleOpen=false">取消</button><button type="button" class="pdm-danger-action" :disabled="recycleLoading || !batchRecycleReason.trim()" @click="confirmBatchRecycle">确认批量移入回收站</button></template>
  </el-dialog>
  <el-dialog v-model="permissionOpen" title="目录独立权限" width="760px"><div class="pdm-permission-list"><div v-for="(rule, index) in permissionRows" :key="rule.id || index" class="pdm-permission-row"><el-select v-model="rule.principalType" style="width:100px"><el-option label="角色" value="Role" /><el-option label="用户" value="User" /></el-select><el-select v-if="rule.principalType === 'Role'" v-model="rule.principalKey" filterable style="width:165px"><el-option v-for="role in roles" :key="role.role" :label="role.name" :value="role.role" /></el-select><UserSelect v-else v-model="rule.principalKey" filterable style="width:165px"><el-option v-for="user in users" :key="user.username" :label="user.displayName" :value="user.username" /></UserSelect><el-checkbox-group :model-value="accessValues(rule)" @update:model-value="setAccess(rule, $event as number[])"><el-checkbox v-for="item in accessOptions" :key="item.value" :value="item.value">{{ item.label }}</el-checkbox></el-checkbox-group><button type="button" class="pdm-text-danger" @click="permissionRows.splice(index, 1)">移除</button></div></div><button type="button" class="pdm-secondary-action" @click="addPermission">添加权限主体</button><template #footer><button type="button" class="pdm-secondary-action" @click="permissionOpen=false">取消</button><button type="button" class="pdm-primary-action" :disabled="pending" @click="savePermissions">保存权限</button></template></el-dialog>
</template>

<style scoped>
.pdm-file-detail-table .is-form-archived td{background:var(--pdm-theme-accent-soft)}
.pdm-folder-toolbar{flex-wrap:wrap}
.pdm-folder-toolbar .pdm-file-actions{margin-inline-start:auto}
.pdm-folder-toolbar .pdm-file-actions button{font-size:12px}
.pdm-folder-node__icon{display:inline-flex;flex:0 0 auto}.pdm-folder-node__icon.is-populated{color:var(--pdm-theme-accent)}.pdm-folder-node__icon.is-populated svg{fill:currentColor}
.pdm-file-column-select{width:42px}.pdm-file-column-actions{width:76px}.pdm-recycle-summary{display:flex;flex-direction:column;gap:5px;margin:14px 0;padding:12px;border:1px solid var(--pdm-border);border-radius:6px;background:var(--pdm-surface-muted)}.pdm-recycle-summary span{font-size:12px;color:var(--pdm-muted)}.pdm-recycle-field{display:flex;flex-direction:column;gap:6px;margin-top:14px}.pdm-recycle-field>span{font-size:12px;color:var(--pdm-text-soft)}.pdm-recycle-field b{color:var(--pdm-danger)}.pdm-document-recycle-dialog ul{margin:8px 0 0;padding-left:20px}.pdm-danger-action{display:inline-flex;min-height:var(--pdm-button-default);align-items:center;gap:5px;border:1px solid var(--pdm-danger-border);border-radius:5px;padding:0 11px;background:var(--pdm-danger-soft);color:var(--pdm-danger);cursor:pointer}.pdm-danger-action:disabled{cursor:not-allowed;opacity:.45}
.pdm-file-actions,.pdm-row-actions,.pdm-upload-strip,.pdm-file-batch-actions{display:flex;align-items:center;gap:8px}.pdm-file-actions{flex-wrap:wrap;justify-content:flex-end}.pdm-file-batch-actions{min-height:34px}.pdm-file-batch-actions>span{color:var(--pdm-text-soft);font-size:12px;white-space:nowrap}.pdm-upload-strip{padding:8px 14px;background:var(--pdm-theme-accent-soft);border-bottom:1px solid var(--pdm-theme-accent-soft-strong)}.pdm-upload-strip>span{max-width:260px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.pdm-upload-strip :deep(.el-progress){flex:1}.pdm-row-actions button,.pdm-icon-action{display:inline-flex;align-items:center;justify-content:center;border:0;background:transparent;color:var(--pdm-blue);cursor:pointer;padding:4px;border-radius:4px}.pdm-row-actions button:hover,.pdm-icon-action:hover{background:var(--pdm-blue-soft)}.is-deleted{opacity:.65}.pdm-deleted-badge{margin-left:8px;color:var(--pdm-orange)}.pdm-file-detail-table th:last-child{width:180px}
.pdm-folder-children{margin:10px 12px 0;border:1px solid var(--pdm-border);border-radius:7px;overflow:hidden;background:var(--pdm-surface);font-size:12px}.pdm-folder-children header,.pdm-folder-child{display:grid;grid-template-columns:minmax(0,1fr) 120px 120px;align-items:center;gap:12px;padding:0 14px}.pdm-folder-children header{height:36px;background:var(--pdm-table-header);color:var(--pdm-muted);font-weight:500}.pdm-folder-child{width:100%;min-height:42px;border:0;border-top:1px solid var(--pdm-border-soft);background:var(--pdm-surface);color:var(--pdm-text);text-align:left;cursor:pointer}.pdm-folder-child:hover{background:var(--pdm-blue-soft)}.pdm-folder-child>span{display:inline-flex;min-width:0;align-items:center;gap:7px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap; color:var(--pdm-text)}.pdm-folder-child>span svg{flex:0 0 auto;color:var(--pdm-theme-accent);fill:currentColor}.pdm-folder-child small{color:var(--pdm-muted)}
.pdm-media-preview-stage{display:grid;place-items:center;min-height:280px;max-height:70vh;background:var(--pdm-text)}.pdm-media-preview-stage img,.pdm-media-preview-stage video{display:block;max-width:100%;max-height:70vh;object-fit:contain}.pdm-media-preview-stage video{width:min(100%,900px)}
:global(.pdm-move-folder-overlay .el-overlay-dialog){align-items:center;justify-content:center;padding:12px}:global(.pdm-move-folder-overlay .el-overlay-dialog>.pdm-move-folder-dialog){width:min(520px,calc(100vw - 24px))!important;height:min(720px,calc(100dvh - 24px));max-height:calc(100dvh - 24px);margin:auto;border-radius:8px;box-shadow:0 16px 42px var(--pdm-shadow-strong)}:global(.pdm-move-folder-overlay .el-overlay-dialog>.pdm-move-folder-dialog .el-dialog__body){display:flex;min-height:0;flex-direction:column;overflow:hidden}.pdm-move-folder-tree{box-sizing:border-box;min-height:0;flex:1 1 auto;padding:8px;border:1px solid var(--pdm-border);border-radius:6px;overflow:auto}.pdm-move-folder-tree :deep(.el-tree-node__content){height:28px}.pdm-folder-node.is-move-disabled{color:var(--pdm-muted)}
</style>

<style scoped>
.pdm-file-detail-table .is-form-archived td{background:var(--pdm-theme-accent-soft)}
:root body .pdm-file-library button.pdm-file-name--preview, :root body .pdm-file-library button.pdm-file-description { border:0 !important; box-shadow:none !important; background:transparent !important; min-width:0 !important; padding:0 !important; }
:global(.pdm-media-preview-dialog .el-dialog__body) { display:flex; min-height:0; overflow:hidden; }
.pdm-project-file-preview { display:flex; flex:1; flex-direction:column; min-height:0; min-width:0; }
.pdm-project-file-text { overflow:auto; white-space:pre-wrap; color:var(--pdm-text); font:inherit; }
</style>
