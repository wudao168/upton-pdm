<script setup lang="ts">
import PersonName from './PersonName.vue'
import OplBoard from './OplBoard.vue'
import ProjectOplImportDialog from './ProjectOplImportDialog.vue'
import OplSpeechInput from './OplSpeechInput.vue'
import OplVoiceAttachments from './OplVoiceAttachments.vue'
import { appendOplFiles, oplAudioMime } from '../oplSpeech'
import { canMoveOpl, oplBoardState, oplBoardStates, oplStates } from '../oplBoard'
import SearchField from './SearchField.vue'
import UserSelect from './UserSelect'
import { canPerformProjectOperation, projectCenterPermissions, useProjectCenterAccess } from '../projectCenterAccess'
const projectAccess = useProjectCenterAccess()
import { computed, defineAsyncComponent, onBeforeUnmount, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Download, Plus, RotateCw as RefreshCw } from '@lucide/vue'
import { completeProjectOpl, getProjectExportMetadata, markProjectOplViewed, PdmApiError, readOplAttachment, readProjectOpl, readProjectOplAssignees, saveProjectOpl, transcribeProjectOpl } from '../api'
import type { ProjectSummary } from '../types'
import type { OplAttachment, OplInput, OplReleaseRecord, OplRow, OplView } from '../projectOpl'
import { oplProjectWorkLabel } from '../projectOpl'
import { useUserDisplayName } from '../userDisplay'
import { downloadOplWorkbook } from '../oplWorkbook'
import { oplOrderKey, readTablePreference, refreshTablePreferences, tablePreferenceVersion, writeTablePreference } from '../plmTablePreferences'

const PdfDrawingViewer = defineAsyncComponent(() => import('./PdfDrawingViewer.vue'))
const QualityIssuePanel = defineAsyncComponent(() => import('./QualityIssuePanel.vue'))
const props = defineProps<{ project: ProjectSummary; currentUsername?: string; companyId?: string; projects?: ProjectSummary[]; token: string; mobile?: boolean; requestedIssueId?: string; showCompanyReviewEntry?: boolean; companyReviewRevision?: number; embeddedView?: OplView; embeddedRows?: OplRow[]; embeddedPaginationTarget?: string }>()
const emit = defineEmits<{ openRelease: [projectId: string, releasePackageId: string]; issueRequestHandled: []; saved: []; openCompanyReview: []; editorLoaded: [view: OplView]; issueViewed: [issueId: string] }>()
const embeddedAccess = computed(() => props.embeddedView && props.project.permissionSchemaVersion === 2 ? projectCenterPermissions(props.project, []) : undefined)
const projectWritable = computed(() => embeddedAccess.value ? canPerformProjectOperation(embeddedAccess.value, 'write') : projectAccess.write.value)
const projectDownload = computed(() => embeddedAccess.value ? canPerformProjectOperation(embeddedAccess.value, 'download') : projectAccess.download.value)
const projectExport = projectAccess.export
const displayUserName = useUserDisplayName()
const view = ref<OplView>({ rows: [], people: [] })
const loading = ref(false), saving = ref(false), error = ref(''), drawer = ref(false), readonly = ref(false)
const editorView = ref<OplView>()
const editorLoading = ref(false), editorError = ref('')
const editorBlocked = computed(() => !!props.embeddedView && (!editorView.value || !!editorError.value))
let editorRequest = 0
watch(() => props.embeddedView, source => {
  if (!source || source === editorView.value || drawer.value && editorView.value) return
  view.value = source
  editorRequest++
  editorView.value = undefined
  editorLoading.value = false
  editorError.value = ''
  if (drawer.value) void loadEditor()
}, { immediate: true })
const speechBusy = ref(false)
const completing = ref<string | null>(null), exporting = ref(false)
const importing = ref(false)
const desktopView = ref<'list' | 'board'>('board')
const viewMode = computed(() => props.mobile || props.embeddedView ? 'list' : desktopView.value)
const listStatus = ref('未完成'), boardStatus = ref('')
const status = computed({ get: () => viewMode.value === 'board' ? boardStatus.value : listStatus.value, set: value => { if (viewMode.value === 'board') boardStatus.value = value; else listStatus.value = value } })
const moving = ref<string | null>(null), detailMode = ref(false)
const query = ref(''), owner = ref(''), priority = ref<string[]>([]), page = ref(1)
const filterStates = computed(() => viewMode.value === 'board' ? oplBoardStates : oplStates)
const priorities = ['紧急', '高', '普通', '低']
const editing = ref<OplRow | null>(null), retained = ref<OplAttachment[]>([]), files = ref<File[]>([])
const voiceAttachments = computed(() => retained.value.flatMap(file => {
  const mime = oplAudioMime(file.name)
  return mime ? [{ ...file, mime }] : []
}))
const empty = (): OplInput => ({ description: '', priority: '普通', status: '待处理', owner: '', dueDate: null, expectedCompletionDate: null, solution: '', expectedRowVersion: 0, attachmentIds: [], relatedProjectId: props.project.parentProjectId ? props.project.id : null })
const draft = ref(empty()), baseline = ref(''), formError = ref('')
const showAssignees = ref(false)
const eligibleAssignees = ref<OplView['people']>([])
const assigneesLoading = ref(false)
const assignees = computed(() => {
  const current = draft.value.owner
  if (!current || eligibleAssignees.value.some(person => person.username === current)) return eligibleAssignees.value
  return [{ username: current, displayName: name(current), canReceiveAssignment: false }, ...eligibleAssignees.value]
})
const drawerTab = ref<'issue' | 'quality'>('issue')
const drawerTabs = ref<{ $el: HTMLElement }>()
const canViewQuality = computed(() => !!editing.value && props.project.effectiveProjectPermissions?.includes('project.quality.view') === true)
watch(canViewQuality, allowed => { if (!allowed) drawerTab.value = 'issue' })
watch(drawerTab, () => {
  const body = drawerTabs.value?.$el.closest('.el-drawer__body')
  if (body) body.scrollTop = 0
}, { flush: 'post' })
const thumbnails = ref<Record<string, string>>({}), previewUrl = ref('')
const thumbnailRequests = new Map<string, Promise<void>>()
const previewKind = ref<'image' | 'pdf' | 'audio'>('image'), previewName = ref('')
const unsupportedPreview = ref<{ row: OplRow; file: OplAttachment }>()
let previewGeneration = 0
function closePreview() { previewGeneration++; if (previewKind.value !== 'image' && previewUrl.value) URL.revokeObjectURL(previewUrl.value); previewUrl.value = ''; unsupportedPreview.value = undefined }
const rootProject = computed(() => view.value.rootProject ?? props.project)
const assigneeProjectId = computed(() => showAssignees.value && drawer.value && !readonly.value
  ? draft.value.relatedProjectId ?? rootProject.value.id : undefined)
watch([assigneeProjectId, () => props.token], async ([projectId, token], _, onCleanup) => {
  eligibleAssignees.value = []
  assigneesLoading.value = false
  if (!projectId) return
  const request = new AbortController()
  onCleanup(() => request.abort())
  assigneesLoading.value = true
  try {
    const people = await readProjectOplAssignees(projectId, token, request.signal)
    if (!request.signal.aborted) eligibleAssignees.value = people
  } catch {
    if (!request.signal.aborted) formError.value = '读取该项目的可分配负责人失败，请重新打开人员选项后重试。'
  } finally {
    if (!request.signal.aborted) assigneesLoading.value = false
  }
})
const projectsById = computed(() => new Map((props.projects ?? []).map(project => [project.id, project])))
function canCreateIn(projectId: string) {
  if (props.project.permissionSchemaVersion !== 2) return projectWritable.value
  const target = projectId === props.project.id ? props.project : projectsById.value.get(projectId)
  return ['project.tab.opl.view', 'project.opl.view', 'project.content.write', 'project.opl.create']
    .every(permission => target?.effectiveProjectPermissions?.includes(permission) === true)
}
const canCreate = computed(() => !view.value.projectWorkStage && canCreateIn(props.project.id))
const canCreateDraft = computed(() => canCreate.value && canCreateIn(draft.value.relatedProjectId ?? rootProject.value.id))
const canUseSpeech = computed(() => projectWritable.value && !readonly.value && (editing.value
  ? props.project.permissionSchemaVersion !== 2 || props.project.effectiveProjectPermissions?.includes('project.opl.edit')
  : canCreateDraft.value))
const subprojects = computed(() => view.value.subprojects ?? [])
const scopedRows = computed(() => props.project.parentProjectId ? view.value.rows.filter(row => row.issue.relatedProjectId === props.project.id) : view.value.rows)
const relatedProject = (id: string | null | undefined) => { const project = subprojects.value.find(item => item.id === id); return project ? project.code : id ? '关联子项目' : '项目整体' }
let generation = 0
const snapshot = () => JSON.stringify({ draft: draft.value, attachments: retained.value.map(x => x.id) })
const dirty = computed(() => drawer.value && !readonly.value && (snapshot() !== baseline.value || files.value.length > 0))
const closed = (state: string) => ['已完成', '已作废'].includes(state)
const today = () => { const d = new Date(); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}` }
const overdue = (row: OplRow) => !row.projectWorkStage && !closed(row.issue.status) && Boolean(row.issue.dueDate && row.issue.dueDate < today())
const activeCount = computed(() => scopedRows.value.filter(row => !row.projectWorkStage && !closed(row.issue.status)).length)
const overdueCount = computed(() => scopedRows.value.filter(overdue).length)
const filtered = computed(() => props.embeddedRows ?? scopedRows.value.filter(({ issue }) =>
  (!query.value.trim() || `${issue.number} ${issue.description} ${issue.solution}`.toLowerCase().includes(query.value.trim().toLowerCase()))
  && (!status.value || (status.value === '未完成' ? !closed(issue.status)
    : (viewMode.value === 'board' ? oplBoardState(issue.status) : issue.status) === status.value))
  && (!owner.value || issue.owner === owner.value) && (!priority.value.length || priority.value.includes(issue.priority))))
const visible = computed(() => filtered.value.slice((page.value - 1) * 20, page.value * 20))
const name = (username: string) => view.value.people.find(x => x.username === username)?.displayName || displayUserName(username, '待分派')
const date = (value: string | null) => value ? new Date(value).toLocaleDateString('sv-SE') : '—'
const releases = (row: OplRow) => [...(row.releases ?? [])].sort((a, b) => b.publishedAt.localeCompare(a.publishedAt))
const imageType = (file: OplAttachment) => ({ jpg: 'image/jpeg', jpeg: 'image/jpeg', png: 'image/png', gif: 'image/gif', webp: 'image/webp' }[file.name.split('.').pop()?.toLowerCase() || ''])
function message(cause: unknown, fallback: string) { console.error(cause); return cause instanceof PdmApiError && cause.status < 500 && /[\u3400-\u9fff]/.test(cause.message) ? cause.message : fallback }
function releaseUrls() { closePreview(); Object.values(thumbnails.value).forEach(URL.revokeObjectURL); thumbnails.value = {}; thumbnailRequests.clear() }
async function load(syncOrder = false) {
  if (moving.value || props.embeddedView) return
  const current = ++generation
  loading.value = true; error.value = ''
  try { const [data] = await Promise.all([
    readProjectOpl(props.project.id, props.token),
    syncOrder && viewMode.value === 'board' ? refreshTablePreferences() : undefined,
  ])
  if (current === generation) { releaseUrls(); view.value = projectWritable.value ? data : { ...data, rows: data.rows.map(row => ({ ...row, canEdit: false, canComplete: false })) } } }
  catch (cause) { if (current === generation) error.value = message(cause, '开口问题加载失败，请检查网络后重试。') }
  finally { if (current === generation) loading.value = false }
}
async function exportExcel() {
  if (!projectExport.value || loading.value || exporting.value || error.value) return
  if (!scopedRows.value.length) { downloadTemplate(); return }
  const current = generation, projectId = props.project.id, projectCode = props.project.code, token = props.token
  const rows = scopedRows.value.map(({ issue }) => [issue.number, relatedProject(issue.relatedProjectId), issue.priority, issue.status,
    issue.description, issue.attachments.map(file => file.name).join('\n'), issue.solution, issue.dueDate || '—', name(issue.owner),
    date(issue.completedAt), date(issue.createdAt), issue.createdByDisplayName || name(issue.createdBy), issue.expectedCompletionDate || '—'])
  const projectScope = props.project.parentProjectId ? '当前子项目' : '当前主项目及子项目'
  exporting.value = true
  try {
    const metadata = await getProjectExportMetadata(projectId, token)
    if (current !== generation || projectId !== props.project.id) return
    downloadOplWorkbook(`${projectCode}_OPL_${metadata.exportedAt.slice(0, 10)}.xlsx`, rows,
      { ...metadata, title: 'OPL开口问题清单', scope: `${projectScope} · 全部${rows.length}条`,
        versionLabel: '数据时间', version: metadata.exportedAt.replace('T', ' ').slice(0, 16), notes: '完整导出，包含全部状态，不受列表筛选与分页影响' })
    ElMessage.success(`已导出${rows.length}条开口问题`)
  } catch (cause) { ElMessage.error(message(cause, '开口问题导出失败，请检查网络后重试。')) }
  finally { exporting.value = false }
}
function downloadTemplate() {
  const project = props.project
  const businessDate = today()
  downloadOplWorkbook(`${project.code}_OPL模板_${businessDate}.xlsx`, [], {
    title: 'OPL开口问题清单', company: '', scope: project.parentProjectId ? '当前子项目 · 空白模板' : '当前主项目及子项目 · 空白模板',
    exportedAt: businessDate, exportedBy: '', versionLabel: '模板', version: '空白',
    notes: '新增问题请留空序号。子项目填写项目号，负责人填写姓名，日期填写 YYYY-MM-DD。',
    fields: [{ key: '主项目号', value: rootProject.value.code }, { key: '主项目名称', value: rootProject.value.name },
      { key: '子项目号', value: project.parentProjectId ? project.code : '—' }],
  })
}
async function afterImport() {
  importing.value = false
  await load()
  emit('saved')
}

async function thumbnail(row: OplRow, file: OplAttachment) {
  const type = imageType(file)
  if (!type || thumbnails.value[file.id]) return
  const pending = thumbnailRequests.get(file.id)
  if (pending) return pending
  const current = generation
  const request = readOplAttachment(props.project.id, row.issue.id, file.id, props.token, true).then(blob => {
    if (current === generation) thumbnails.value[file.id] = URL.createObjectURL(new Blob([blob], { type }))
  }).catch(() => { /* 文件名仍可点击并显示明确错误，不阻塞清单。 */ })
  thumbnailRequests.set(file.id, request)
  try {
    await request
  } finally { if (thumbnailRequests.get(file.id) === request) thumbnailRequests.delete(file.id) }
}
watch(visible, rows => { if (props.embeddedView) return; rows.forEach(row => row.issue.attachments.slice(0, 2).forEach(file => { void thumbnail(row, file) })) }, { immediate: true })
watch([query, status, owner, priority], () => { page.value = 1 })
watch(filtered, rows => { page.value = Math.min(page.value, Math.max(1, Math.ceil(rows.length / 20))) })
function prepareEditor(row: OplRow | null) {
  editing.value = row; readonly.value = !projectWritable.value || !!row && !row.canEdit; files.value = []; formError.value = ''
  detailMode.value = readonly.value && !!row
  retained.value = row ? [...row.issue.attachments] : []
  draft.value = row ? { description: row.issue.description, priority: row.issue.priority, status: row.issue.status, owner: row.issue.owner, dueDate: row.issue.dueDate, expectedCompletionDate: row.issue.expectedCompletionDate ?? null, solution: row.issue.solution, expectedRowVersion: row.issue.rowVersion, attachmentIds: row.issue.attachments.map(x => x.id), relatedProjectId: row.issue.relatedProjectId ?? null } : empty()
  baseline.value = snapshot()
}
function open(row: OplRow | null = null) {
  if (moving.value || !row && !canCreate.value) return
  drawerTab.value = 'issue'
  showAssignees.value = false
  editorError.value = ''
  prepareEditor(row)
  drawer.value = true
  if (row) {
    if (!editorBlocked.value) void markViewed(row)
    window.dispatchEvent(new CustomEvent('pdm-tab-content-viewed', { detail: { projectId: props.project.id, tab: 'opl' } }))
  }
}
async function openFromList(row: OplRow | null = null) {
  if (drawer.value || moving.value || !row && !canCreate.value) return
  if (props.embeddedView && editorView.value && props.embeddedView !== editorView.value) {
    view.value = props.embeddedView
    editorView.value = undefined
  }
  open(row)
  if (editorBlocked.value) await loadEditor()
}
async function loadEditor() {
  if (editorLoading.value) return
  const request = ++editorRequest
  const current = generation
  editorLoading.value = true
  editorError.value = ''
  try {
    const result = await readProjectOpl(props.project.id, props.token)
    if (current !== generation || request !== editorRequest) return
    view.value = result
    editorView.value = result
    emit('editorLoaded', result)
    if (!drawer.value || !editing.value) return
    const id = editing.value.issue.id
    const latest = result.rows.find(item => item.issue.id === id)
    if (!latest) {
      drawer.value = false
      ElMessage.warning('当前项目已无法查看此问题，请重新选择。')
      return
    }
    prepareEditor(latest)
    void markViewed(latest)
  } catch (cause) {
    if (current === generation && request === editorRequest) editorError.value = message(cause, '问题编辑信息读取失败，请重试。')
  } finally {
    if (current === generation && request === editorRequest) editorLoading.value = false
  }
}
watch([() => props.requestedIssueId, loading], ([id, busy]) => {
  if (!id || busy || generation === 0 || error.value) return
  const row = scopedRows.value.find(item => item.issue.id === id)
  if (row) open(row)
  else ElMessage.warning('该开口问题已不在当前项目范围内，请刷新待办。')
  emit('issueRequestHandled')
})
// Keep manual display order separate from the issue list and export order.
const boardOrder = ref<Record<string, string[]>>({})
const orderKey = computed(() => props.currentUsername && props.companyId && props.project.id
  ? oplOrderKey(props.currentUsername, props.companyId, props.project.id)
  : '')
watch(() => {
  void tablePreferenceVersion.value
  return orderKey.value ? readTablePreference(orderKey.value) : null
}, value => {
  boardOrder.value = {}
  if (!value) return
  try {
    const saved = JSON.parse(value)
    for (const status of oplStates) {
      const ids = saved?.[status]
      if (Array.isArray(ids) && ids.every(id => typeof id === 'string')) {
        const column = oplBoardState(status)
        boardOrder.value[column] = [...new Set<string>([...(boardOrder.value[column] ?? []), ...ids])]
      }
    }
  } catch { /* 缓存不可用或损坏时沿用接口顺序。 */ }
}, { immediate: true })
function reorder(status: string, ids: string[]) {
  const visible = new Set(ids)
  const current = new Set(scopedRows.value.filter(row => oplBoardState(row.issue.status) === status).map(row => row.issue.id))
  // Preserve hidden slots even on the first drag under a filter.
  const prior = (boardOrder.value[status] ?? []).filter(id => current.delete(id))
  prior.push(...current)
  let i = 0
  const merged = prior.map(id => visible.has(id) ? ids[i++] : id)
  boardOrder.value[status] = merged.concat(ids.slice(i))
  const key = orderKey.value
  if (!key) return
  const warn = () => {
    if (orderKey.value === key) ElMessage.warning('看板顺序未同步到账号，请检查网络后重新拖动保存。')
  }
  void writeTablePreference(key, JSON.stringify(boardOrder.value)).then(synced => { if (!synced) warn() }, warn)
}
async function moveIssue(row: OplRow, target: string, ids?: string[]) {
  if (!projectWritable.value || loading.value || saving.value || completing.value || moving.value || drawer.value || !canMoveOpl(row, target)) return
  const current = generation, projectId = props.project.id, token = props.token
  moving.value = row.issue.id
  try {
    const issue = target === '已完成'
      ? await completeProjectOpl(projectId, row.issue.id, row.issue.rowVersion, token, true)
      : await saveProjectOpl(projectId, row.issue.id, {
        description: row.issue.description, priority: row.issue.priority, status: target, owner: row.issue.owner,
        dueDate: row.issue.dueDate, solution: row.issue.solution, expectedRowVersion: row.issue.rowVersion,
        attachmentIds: row.issue.attachments.map(file => file.id), relatedProjectId: row.issue.relatedProjectId ?? null,
        notifyGroup: true,
      }, [], token)
    if (current !== generation || projectId !== props.project.id) return
    view.value.rows = view.value.rows.map(item => item.issue.id === issue.id ? { ...item, issue } : item)
    if (ids && issue.status === target) reorder(target, ids)
    emit('saved')
    ElMessage.success('实施状态已更新为“' + issue.status + '”。'); showNotification(issue)
  } catch (cause) { if (current === generation) ElMessage.error(message(cause, '状态更新失败，卡片已保留在原状态，请检查网络后重试。')) }
  finally { moving.value = null }
}
async function markViewed(row: OplRow) {
  if (!row.isNew) return
  const current = generation
  try {
    await markProjectOplViewed(props.project.id, row.issue.id, props.token)
    if (current === generation) {
      view.value.rows = view.value.rows.map(item => item.issue.id === row.issue.id ? { ...item, isNew: false } : item)
      if (props.embeddedView) emit('issueViewed', row.issue.id)
    }
  } catch { if (current === generation) ElMessage.warning('问题已打开，查看状态同步失败，NEW 标记暂时保留，请稍后刷新重试。') }
}
async function close(done?: () => void) {
  if (saving.value || speechBusy.value) return
  if (dirty.value) {
    try { await ElMessageBox.confirm('当前问题有未保存修改，关闭将放弃这些内容。', '关闭问题抽屉', { confirmButtonText: '放弃修改', cancelButtonText: '继续编辑', type: 'warning' }) }
    catch { return }
  }
  drawer.value = false; done?.()
}
async function openRelease(record: OplReleaseRecord) {
  await close()
  if (!drawer.value) emit('openRelease', record.projectId, record.releasePackageId)
}
function selectFiles(event: Event) {
  const input = event.target as HTMLInputElement
  const selected = appendOplFiles(files.value, Array.from(input.files || []), retained.value.length)
  input.value = ''
  if (!selected) {
    ElMessage.warning('最多10个附件，单个应为1字节至10MB，单次总大小不超过30MB。'); return
  }
  files.value = selected
}
function recognizeSpeech(wave: Blob, signal: AbortSignal) {
  return transcribeProjectOpl(props.project.id, editing.value?.issue.id ?? null, draft.value.relatedProjectId ?? null, wave, props.token, signal)
}
async function save() {
  if (editorBlocked.value || !projectWritable.value || readonly.value || editing.value && !editing.value.canEdit || saving.value || speechBusy.value) return
  formError.value = ''
  if (!editing.value && !canCreateDraft.value) {
    formError.value = '当前账号无权在选中的项目新增开口问题。'
    return
  }
  if (!draft.value.description.trim()) { formError.value = '请填写问题描述。'; return }
  if (draft.value.status === '待确认' && !draft.value.solution.trim()) { formError.value = '请填写解决措施后再提交确认。'; return }
  saving.value = true
  try {
    const issue = await saveProjectOpl(props.project.id, editing.value?.issue.id || null, { ...draft.value, dueDate: draft.value.dueDate || null, expectedCompletionDate: draft.value.expectedCompletionDate || null, relatedProjectId: draft.value.relatedProjectId || null, attachmentIds: retained.value.map(x => x.id), notifyGroup: !!editing.value }, files.value, props.token)
    emit('saved')
    drawer.value = false; files.value = []; ElMessage.success('开口问题已保存'); showNotification(issue); await load()
  } catch (cause) { formError.value = message(cause, '问题保存失败，请检查网络后重试，填写内容已保留。') }
  finally { saving.value = false }
}
async function complete(row: OplRow) {
  if (loading.value || saving.value || completing.value || !row.canComplete || closed(row.issue.status)) return
  completing.value = row.issue.id
  try {
    const issue = await completeProjectOpl(props.project.id, row.issue.id, row.issue.rowVersion, props.token, true)
    view.value.rows = view.value.rows.map(item => item.issue.id === issue.id ? { ...item, issue } : item)
    emit('saved')
    ElMessage.success('问题已完成，已自动记录完成日期。')
    showNotification(issue)
  } catch (cause) { ElMessage.error(message(cause, '确认完成失败，请检查网络后重试。')) }
  finally { completing.value = null }
}
function showNotification(issue: OplRow['issue']) {
  if (issue.notification) ElMessage({ type: issue.notification.sent && issue.notification.message === '群通知已发送。' ? 'success' : 'warning', message: issue.notification.message, duration: 7000 })
}
async function loadVoiceAttachment(file: OplAttachment) {
  if (!editing.value) throw new Error('请重新打开开口问题后播放录音。')
  return readOplAttachment(props.project.id, editing.value.issue.id, file.id, props.token, true)
}
async function attachment(row: OplRow, file: OplAttachment) {
  closePreview()
  const current = previewGeneration
  previewName.value = file.name
  try {
    if (imageType(file)) {
      await thumbnail(row, file)
      if (current !== previewGeneration) return
      if (!thumbnails.value[file.id]) throw new Error('图片读取失败')
      previewKind.value = 'image'; previewUrl.value = thumbnails.value[file.id]!
      return
    }
    const audio = oplAudioMime(file.name)
    const pdf = /\.pdf$/i.test(file.name)
    if (!audio && !pdf) { unsupportedPreview.value = { row, file }; return }
    const blob = await readOplAttachment(props.project.id, row.issue.id, file.id, props.token, true)
    if (current !== previewGeneration) return
    previewKind.value = audio ? 'audio' : 'pdf'
    previewUrl.value = URL.createObjectURL(new Blob([blob], { type: audio || 'application/pdf' }))
  } catch (cause) { if (current === previewGeneration) ElMessage.error(message(cause, '附件读取失败，请检查网络或联系管理员。')) }
}
async function downloadUnsupportedAttachment() {
  const selection = unsupportedPreview.value
  if (!selection || !projectDownload.value) return
  try {
    const { row, file } = selection
    const blob = await readOplAttachment(props.project.id, row.issue.id, file.id, props.token)
    if (unsupportedPreview.value !== selection || !projectDownload.value) return
    const url = URL.createObjectURL(blob), link = document.createElement('a')
    link.href = url; link.download = file.name; link.click(); setTimeout(() => URL.revokeObjectURL(url), 1000)
  } catch (cause) { ElMessage.error(message(cause, '附件下载失败，请检查网络或联系管理员。')) }
}
function beforeUnload(event: BeforeUnloadEvent) { if (dirty.value || saving.value || moving.value || speechBusy.value) { event.preventDefault(); event.returnValue = '' } }
defineExpose({ canCreate, openNew: () => openFromList(), hasOpenPanel: () => drawer.value || Boolean(previewUrl.value || unsupportedPreview.value), canLeave: () => !dirty.value && !saving.value && !completing.value && !moving.value && !speechBusy.value })
function refreshOnFocus() { if (!loading.value && !drawer.value && !saving.value && !completing.value && !moving.value && !exporting.value && !previewUrl.value && !unsupportedPreview.value) void load(true) }
window.addEventListener('beforeunload', beforeUnload)
window.addEventListener('focus', refreshOnFocus)
onBeforeUnmount(() => { generation++; releaseUrls(); window.removeEventListener('beforeunload', beforeUnload); window.removeEventListener('focus', refreshOnFocus) })
void load()
</script>

<template>
  <section class="pdm-panel pdm-manager-panel opl-manager" :class="{ 'opl-manager--embedded': embeddedView }" aria-label="开口问题清单">
    <header v-if="!embeddedView" class="pdm-panel-header"><div><span v-if="project.parentProjectId" class="opl-scope">当前子项目：{{ project.code }} · {{ project.name }}</span><span class="opl-counts">全部 {{ scopedRows.length }} · 未完成 {{ activeCount }} · <span :class="{ 'opl-overdue': overdueCount > 0 }">已逾期 {{ overdueCount }}</span> · 已完成 {{ scopedRows.filter(row => row.issue.status === '已完成').length }}</span></div><div class="opl-actions"><div v-if="!mobile" class="opl-view-switch" aria-label="OPL显示方式"><button type="button" :aria-pressed="viewMode === 'list'" @click="desktopView = 'list'">列表</button><button type="button" :aria-pressed="viewMode === 'board'" @click="desktopView = 'board'">看板</button></div><el-button v-if="projectExport" :disabled="loading || !!error" :loading="exporting" :title="scopedRows.length ? '导出当前项目范围的全部开口问题（不受筛选影响）' : '下载 OPL 空白模板'" @click="exportExcel"><Download v-if="!mobile && !exporting" :size="14" />导出</el-button><el-button v-if="canCreate" :disabled="loading || !!error || !!moving" @click="importing = true">导入</el-button><el-button v-if="!mobile" :disabled="loading || !!moving" @click="load(true)"><RefreshCw :size="14" />刷新</el-button><el-button type="primary" :disabled="loading || !!error || !!moving" v-if="canCreate" @click="open()"><Plus v-if="!mobile" :size="14" />新增问题</el-button></div></header>
    <ProjectOplImportDialog v-if="importing && canCreate" :project-id="project.id" :token="token"
      :download-template="downloadTemplate" @close="importing = false" @saved="afterImport" />
    <div v-if="!embeddedView" class="opl-filters"><SearchField><el-input v-model="query" aria-label="搜索开口问题" placeholder="搜索问题描述 / 编号" clearable /></SearchField><el-select v-model="status" aria-label="筛选实施状态" placeholder="全部状态"><el-option label="全部状态" value="" /><el-option label="未完成" value="未完成" /><el-option v-for="item in filterStates" :key="item" :label="item" :value="item" /></el-select><UserSelect v-model="owner" aria-label="筛选负责人" placeholder="全部负责人" clearable filterable><el-option v-for="person in view.people" :key="person.username" :label="person.displayName" :value="person.username" /></UserSelect><el-select v-model="priority" aria-label="筛选优先级" placeholder="全部优先级" multiple collapse-tags collapse-tags-tooltip clearable><el-option v-for="item in priorities" :key="item" :label="item" :value="item" /></el-select></div>
    <el-alert v-if="error" :title="error" type="error" :closable="false" />
    <OplBoard :order="boardOrder" @reorder="reorder" v-if="viewMode === 'board'" :rows="filtered" :busy="loading || saving || !!completing || !!moving" :moving-id="moving" :name="name" :overdue="overdue" @open="open" @move="moveIssue" />
    <div v-else-if="mobile" class="mobile-opl-list" v-loading="loading">
      <article v-for="row in visible" :key="row.issue.id" class="mobile-opl-card">
        <header><strong>#{{ row.issue.number }}</strong><span>{{ oplProjectWorkLabel(row.projectWorkStage) || row.issue.status }} · {{ row.issue.priority }}</span><span v-if="overdue(row)" class="opl-overdue">已逾期</span></header>
        <p>{{ row.issue.description }}</p><p v-if="row.issue.solution">解决措施：{{ row.issue.solution }}</p>
        <small>{{ relatedProject(row.issue.relatedProjectId) }} · 负责人 <PersonName :name="name(row.issue.owner)" /> · 需求日期 {{ row.issue.dueDate || '未设置' }}</small>
        <footer><el-button @click="open(row)">{{ row.canEdit ? '查看 / 编辑' : '查看详情' }}</el-button><el-button v-if="!closed(row.issue.status) && row.canComplete" :disabled="loading || saving || !!completing" @click="complete(row)">确认完成</el-button><el-button v-for="file in row.issue.attachments" :key="file.id" @click="attachment(row, file)">{{ file.name }}</el-button></footer>
      </article>
      <p v-if="!loading && !visible.length">暂无符合条件的开口问题。</p>
    </div>
    <div v-else class="opl-table-wrap" v-loading="loading"><el-table :data="visible" height="100%" stripe border row-key="issue.id" empty-text="暂无符合条件的开口问题" class="opl-table" @row-click="openFromList">
      <el-table-column label="状态" width="56" fixed class-name="opl-status-column pdm-column-fixed-width"><template #default="{ row }"><div class="opl-status-markers"><span v-if="row.isNew" class="opl-capsule" aria-label="新增未查看">NEW</span><span v-if="overdue(row)" class="opl-capsule opl-capsule--overdue" aria-label="已逾期">逾期</span></div></template></el-table-column>
      <el-table-column label="序号" width="100" fixed><template #default="{ row }">{{ row.issue.number }}</template></el-table-column>
      <el-table-column label="子项目" width="200" show-overflow-tooltip><template #default="{ row }">{{ relatedProject(row.issue.relatedProjectId) }}</template></el-table-column>
      <el-table-column label="优先级" width="100"><template #default="{ row }"><el-tag :type="['紧急', '高'].includes(row.issue.priority) ? 'danger' : 'info'" size="small">{{ row.issue.priority }}</el-tag></template></el-table-column>
      <el-table-column label="实施状态" width="100"><template #default="{ row }"><el-tag :type="row.projectWorkStage ? 'info' : row.issue.status === '已完成' ? 'success' : row.issue.status === '处理中' ? 'warning' : 'info'" size="small">{{ oplProjectWorkLabel(row.projectWorkStage) || row.issue.status }}</el-tag></template></el-table-column>
      <el-table-column prop="issue.description" label="问题描述" width="300"><template #default="{ row }"><span class="opl-description" :title="row.issue.description">{{ row.issue.description }}</span></template></el-table-column>
      <el-table-column v-if="!embeddedView" label="附件" width="200"><template #default="{ row }"><div class="opl-attachments"><button v-for="file in row.issue.attachments.slice(0, 2)" :key="file.id" :title="file.name" :aria-label="`查看附件 ${file.name}`" @click.stop="attachment(row, file)"><img v-if="thumbnails[file.id]" :src="thumbnails[file.id]" :alt="file.name"><span v-else>{{ file.name }}</span></button><button v-if="row.issue.attachments.length > 2" @click.stop="openFromList(row)">+{{ row.issue.attachments.length - 2 }}</button></div><span v-if="!row.issue.attachments.length">—</span></template></el-table-column>
      <el-table-column prop="issue.solution" label="解决措施" width="300" show-overflow-tooltip />
      <el-table-column label="需求日期" width="200"><template #default="{ row }">{{ row.issue.dueDate || '—' }}</template></el-table-column>
      <el-table-column label="负责人" width="100"><template #default="{ row }"><PersonName :name="name(row.issue.owner)" /></template></el-table-column>
      <el-table-column v-if="!embeddedView" label="完成日期" width="200"><template #default="{ row }"><button v-if="!closed(row.issue.status) && row.canComplete" class="pdm-text-action" :disabled="loading || saving || !!completing" @click.stop="complete(row)">{{ completing === row.issue.id ? '完成中…' : '完成' }}</button><span v-else>{{ date(row.issue.completedAt) }}</span></template></el-table-column>
      <el-table-column v-if="!embeddedView" label="图纸数量" width="100"><template #default="{ row }"><span :title="'最近一次成功关联发布包的图纸总数'">{{ releases(row)[0]?.drawingCount ?? '—' }}</span></template></el-table-column>
      <el-table-column v-if="!embeddedView" label="最近发布日期" width="150"><template #default="{ row }">{{ date(releases(row)[0]?.publishedAt ?? null) }}</template></el-table-column>
      <el-table-column label="提交日期" width="200"><template #default="{ row }">{{ date(row.issue.createdAt) }}</template></el-table-column>
      <el-table-column v-if="!embeddedView" label="提交人" width="100"><template #default="{ row }"><PersonName :name="row.issue.createdByDisplayName || name(row.issue.createdBy)" /></template></el-table-column>
      <el-table-column label="操作" width="200" fixed="right"><template #default="{ row }"><button class="pdm-text-action" @click.stop="openFromList(row)">查看</button><button v-if="row.canEdit" class="pdm-text-action" @click.stop="openFromList(row)">编辑</button></template></el-table-column>
    </el-table></div>
    <Teleport :to="embeddedPaginationTarget || 'body'" :disabled="!embeddedPaginationTarget">
      <component :is="embeddedPaginationTarget ? 'div' : 'footer'" :class="embeddedPaginationTarget ? 'opl-inline-pagination' : 'opl-footer'"><span>共 {{ filtered.length }} 条</span><el-pagination v-if="viewMode === 'list'" v-model:current-page="page" :page-size="20" :total="filtered.length" layout="prev, pager, next" /></component>
    </Teleport>
    <el-drawer class="opl-drawer" v-model="drawer" direction="rtl" :title="readonly ? '查看开口问题' : editing ? '编辑开口问题' : '新增开口问题'" size="min(680px, 100vw)" append-to-body destroy-on-close :before-close="close" :close-on-click-modal="true">
      <el-tabs ref="drawerTabs" v-model="drawerTab" class="opl-drawer-tabs" :class="{ 'opl-drawer-tabs--single': !canViewQuality }" aria-label="开口问题抽屉页签">
        <el-tab-pane name="issue" label="开口问题" class="opl-drawer-issue">
      <p v-if="editorBlocked && editorLoading" role="status" class="opl-meta">正在补齐问题资料…</p>
      <div v-if="editorError" role="alert" class="opl-meta">{{ editorError }} <button type="button" class="pdm-text-action" @click="loadEditor">重试</button></div>
      <section v-if="detailMode && editing" class="opl-detail" aria-label="开口问题详情">
        <div class="opl-detail__breadcrumb">{{ rootProject.code }} › OPL › #{{ editing.issue.number }} · {{ relatedProject(editing.issue.relatedProjectId) }}</div>
        <div class="opl-detail__creator">提交者：<strong><PersonName :name="editing.issue.createdByDisplayName || name(editing.issue.createdBy)" /></strong></div>
        <h2 class="opl-detail__description">{{ editing.issue.description }}</h2>
        <OplVoiceAttachments :key="editing.issue.id" :files="voiceAttachments" :load="loadVoiceAttachment" :active="drawer && drawerTab === 'issue'" />
        <div class="opl-detail__properties"><span class="opl-board-priority" :data-priority="editing.issue.priority">{{ editing.issue.priority }}</span><span>{{ oplProjectWorkLabel(editing.projectWorkStage) || editing.issue.status }}</span><span class="opl-board-owner"><PersonName :name="name(editing.issue.owner)" /></span></div>
        <dl class="opl-detail__dates"><div><dt>提交日期</dt><dd>{{ date(editing.issue.createdAt) }}</dd></div><div><dt>需求完成日期</dt><dd :class="{ 'opl-overdue': overdue(editing) }">{{ editing.issue.dueDate || '未设置' }}</dd></div><div><dt>预计完成日期</dt><dd>{{ editing.issue.expectedCompletionDate || '未设置' }}</dd></div></dl>
        <section class="opl-detail__solution"><h3>解决措施</h3><p>{{ editing.issue.solution || '尚未填写解决措施' }}</p></section>
      </section>
      <el-form v-else label-position="top" :disabled="saving || readonly || editorBlocked" class="opl-form" @submit.prevent="save">
        <div class="opl-project-fields"><el-form-item label="所属项目"><el-input :model-value="`${rootProject.code} · ${rootProject.name}`" disabled /></el-form-item>
        <el-form-item label="子项目"><el-select v-model="draft.relatedProjectId" aria-label="关联子项目" :disabled="speechBusy" clearable filterable placeholder="不选择，表示项目整体问题"><el-option v-for="item in subprojects" :key="item.id" :label="`${item.code} · ${item.name}`" :value="item.id" :disabled="!editing && !canCreateIn(item.id)" /></el-select></el-form-item></div>
        <el-form-item label="问题描述" required>
          <el-input v-model="draft.description" aria-label="问题描述" type="textarea" :rows="4" maxlength="2000" show-word-limit placeholder="请描述现场问题" />
          <OplVoiceAttachments v-if="editing" :key="editing.issue.id" :files="voiceAttachments" :load="loadVoiceAttachment" :active="drawer && drawerTab === 'issue'" />
          <OplSpeechInput v-if="drawer && canUseSpeech" v-model:description="draft.description" v-model:files="files" :retained="retained.length" :disabled="saving || editorBlocked" :transcribe="recognizeSpeech" @busy="speechBusy = $event" />
        </el-form-item>
        <div class="opl-form-grid"><el-form-item label="优先级"><el-select v-model="draft.priority" aria-label="优先级"><el-option v-for="item in priorities" :key="item" :label="item" :value="item" /></el-select></el-form-item><el-form-item label="实施状态"><el-select v-model="draft.status" aria-label="实施状态"><el-option v-for="item in oplBoardStates" :key="item" :label="item" :value="item" :disabled="item === '已完成' && editing !== null && !editing.canComplete && editing.issue.status !== '已完成'" /></el-select></el-form-item><el-form-item label="负责人"><UserSelect v-model="draft.owner" aria-label="负责人" clearable filterable placeholder="待分派" :loading="assigneesLoading" @visible-change="showAssignees = $event"><el-option v-for="person in assignees" :key="person.username" :label="person.displayName" :value="person.username" :disabled="person.canReceiveAssignment === false" /></UserSelect></el-form-item><el-form-item label="需求完成日期"><el-date-picker v-model="draft.dueDate" aria-label="需求完成日期" type="date" value-format="YYYY-MM-DD" placeholder="请选择日期" style="width:100%" /></el-form-item></div>
        <el-form-item label="预计完成日期"><el-date-picker v-model="draft.expectedCompletionDate" aria-label="预计完成日期" type="date" value-format="YYYY-MM-DD" placeholder="请选择日期" /></el-form-item>
        <el-form-item label="解决措施"><el-input v-model="draft.solution" aria-label="解决措施" type="textarea" :rows="4" maxlength="4000" show-word-limit placeholder="请填写处理过程和解决结果" /></el-form-item>
      </el-form>
      <section class="opl-upload"><strong>图片和附件</strong><label v-if="!readonly" class="opl-file-picker">上传图片 / 附件<input type="file" multiple :disabled="saving || editorBlocked" aria-label="上传图片和附件" @change="selectFiles"></label><small v-if="!readonly">最多10个附件，单个不超过10MB，单次总大小不超过30MB。</small><div v-for="file in retained" :key="file.id" class="opl-file"><button class="pdm-text-action" @click="editing && attachment(editing, file)">{{ file.name }}</button><button v-if="!readonly" class="pdm-text-action" :disabled="saving || editorBlocked" @click="retained = retained.filter(item => item.id !== file.id)">移除</button></div><div v-for="(file, index) in files" :key="index" class="opl-file"><span>{{ file.name }}</span><button class="pdm-text-action" :disabled="saving || editorBlocked" @click="files.splice(index, 1)">移除</button></div><span v-if="readonly && !retained.length">暂无附件</span></section>
      <label v-if="mobile && !readonly" class="opl-file-picker">拍照添加图片<input type="file" accept="image/*" capture="environment" :disabled="saving || editorBlocked" aria-label="拍照添加问题图片" @change="selectFiles"></label>
      <section v-if="editing" class="opl-release-history" aria-label="关联发布记录">
        <strong>关联发布记录（{{ releases(editing).length }} 次）</strong>
        <div class="opl-release-scroll"><table v-if="releases(editing).length"><thead><tr><th>发布单号</th><th>BOM类型</th><th>图纸数量</th><th>发布日期</th></tr></thead><tbody><tr v-for="record in releases(editing)" :key="record.releasePackageId"><td><button type="button" class="pdm-text-action" @click="openRelease(record)">{{ record.packageNumber }}</button></td><td>{{ record.bomType }}</td><td>{{ record.drawingCount }}</td><td>{{ date(record.publishedAt) }}</td></tr></tbody></table><p v-else>暂无成功关联的发布记录。</p></div>
      </section>
      <p v-if="editing && !detailMode" class="opl-meta">提交人：<PersonName :name="editing.issue.createdByDisplayName || name(editing.issue.createdBy)" /> · 提交日期：{{ date(editing.issue.createdAt) }} · 最近更新：<PersonName :name="editing.issue.updatedBy === editing.issue.createdBy ? (editing.issue.createdByDisplayName || name(editing.issue.updatedBy)) : name(editing.issue.updatedBy)" /></p>
      <el-alert v-if="formError" :title="formError" type="error" :closable="false" />
        </el-tab-pane>
        <el-tab-pane v-if="canViewQuality && editing" name="quality" label="质量闭环" :disabled="saving || speechBusy || editorBlocked" lazy>
          <QualityIssuePanel v-if="drawer" :key="editing.issue.id" :project-id="editing.issue.relatedProjectId || editing.issue.projectId" :issue-id="editing.issue.id" :token="token" :show-company-review-entry="showCompanyReviewEntry" :company-review-revision="companyReviewRevision" compact :active="drawerTab === 'quality'" @open-company-review="emit('openCompanyReview')" @updated="embeddedView ? emit('saved') : load()" />
        </el-tab-pane>
      </el-tabs>
      <template #footer><el-button :disabled="saving || speechBusy" @click="close()">{{ readonly ? '关闭' : '取消' }}</el-button><el-button v-if="!readonly && drawerTab === 'issue'" type="primary" :loading="saving" :disabled="editorBlocked || speechBusy || !editing && !canCreateDraft" @click="save">保存问题</el-button></template>
    </el-drawer>
    <el-dialog :model-value="!!previewUrl || !!unsupportedPreview" :title="previewName" width="min(1000px, 95vw)" append-to-body @close="closePreview"><PdfDrawingViewer v-if="previewUrl && previewKind === 'pdf'" :url="previewUrl" /><audio v-else-if="previewUrl && previewKind === 'audio'" :src="previewUrl" controls aria-label="回听OPL录音" style="width:100%"></audio><img v-else-if="previewUrl" :src="previewUrl" alt="问题附件预览" style="display:block;max-width:100%;max-height:75vh;margin:auto"><p v-else-if="unsupportedPreview">此附件暂不支持在线预览。</p><template #footer><a v-if="projectDownload && previewUrl" :href="previewUrl" :download="previewName">下载附件</a><el-button v-else-if="projectDownload && unsupportedPreview" @click="downloadUnsupportedAttachment">下载附件</el-button></template></el-dialog>
  </section>
</template>

<style scoped>
.opl-manager{display:flex;flex-direction:column;flex:1;min-width:0;min-height:0;overflow:hidden;gap:var(--pdm-container-gap,10px)}
.opl-manager .pdm-panel-header{display:flex;align-items:center;justify-content:space-between;gap:12px;flex-wrap:wrap;margin:0}
.opl-scope{display:block;margin-bottom:5px; color:var(--pdm-text);font-size:var(--pdm-font-size-body)}
.opl-inline-pagination { display: flex; align-items: center; gap: 6px; color: var(--pdm-muted); white-space: nowrap; font-size: var(--pdm-font-size-body); }
.opl-counts,.opl-meta,.opl-footer,.opl-upload small{color:var(--pdm-muted);font-size:var(--pdm-font-size-body)}.opl-actions{display:flex;align-items:center;gap:5px}.opl-actions .el-button{box-sizing:border-box;width:80px;min-width:80px;max-width:80px;height:30px;min-height:30px;flex:0 0 80px;padding:0;margin:0;font-size:12px}.opl-actions svg{margin-right:4px}
.opl-counts { font-size: 14px; }
.opl-filters{display:flex;flex-wrap:wrap;align-items:center;gap:8px}.opl-filters>.el-input{flex:1 1 210px;max-width:360px}.opl-filters>.el-select{width:145px}
.opl-table-wrap{flex:1;min-height:160px;min-width:0;overflow:hidden}.opl-description{text-align:left;white-space:pre-wrap;overflow-wrap:anywhere}.opl-overdue{color:var(--pdm-danger,var(--pdm-danger))}
.opl-manager--embedded { flex:1 1 auto; min-height:0; padding:0; border:0; }
.opl-manager--embedded .opl-table-wrap { min-height:0; }
.opl-attachments{display:flex;gap:4px;align-items:center}.opl-attachments button{padding:0;border:0;background:transparent; color:var(--pdm-text);max-width:54px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;cursor:pointer}.opl-attachments img{width:44px;height:36px;object-fit:cover;border-radius:3px}.opl-footer{display:flex;justify-content:space-between;align-items:center;flex-wrap:wrap}.opl-table .pdm-text-action+.pdm-text-action{margin-left:8px}
.opl-form-grid{display:grid;grid-template-columns:1fr 1fr;gap:0 16px}.opl-upload{display:flex;flex-direction:column;gap:10px}.opl-file-picker{border:1px dashed var(--pdm-border);padding:16px;display:flex;flex-direction:column;gap:10px;border-radius:var(--pdm-radius-panel)}.opl-file{display:flex;align-items:center;justify-content:space-between;gap:12px;overflow-wrap:anywhere}.opl-file>.pdm-text-action:first-child{text-align:left}.opl-meta{margin-top:20px}
@media(max-width:600px){.opl-form-grid{grid-template-columns:1fr}.opl-filters>.el-select{flex:1 1 120px}.opl-filters>.el-input{max-width:none}.opl-counts{line-height:1.8}}
.opl-table :deep(.el-table__row) { height: 30px; cursor: pointer; }
.opl-table :deep(.el-table__body .el-table__cell) { height: 30px; padding: 0; }
.opl-table :deep(.el-table__cell) { text-align: center; }
.opl-capsule { display: inline-flex; flex-shrink: 0; align-items: center; justify-content: center; box-sizing: border-box; width: 39px; height: 18px; padding: 0 5px; border-radius: 20px; background: var(--pdm-theme-accent-soft-strong); color:var(--pdm-text); font-size: 11px; font-weight: 700; line-height: 18px; letter-spacing: .3px; white-space: nowrap; vertical-align: middle; }
.opl-capsule--overdue { background: color-mix(in srgb, var(--pdm-danger-soft) 60%, var(--pdm-danger-border)); color: var(--pdm-danger); }
.opl-status-markers { display: flex; flex-direction: column; align-items: center; gap: 2px; padding: 2px 0; }
.opl-table :deep(.opl-status-column .cell) { padding: 0 4px; }
.opl-table :deep(.cell) { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; line-height: 20px; }
.opl-description { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.opl-attachments { justify-content: center; max-height: 28px; overflow: hidden; }
.opl-attachments img { height: 24px; width: 28px; }
:global(.opl-drawer .el-drawer__body) { min-height: 0; overflow: auto; display: flex; flex-direction: column; gap: 8px; padding: 12px 16px; }
:global(.opl-drawer .el-drawer__header) { margin-bottom: 0; flex: 0 0 auto; }
:global(.opl-drawer .el-drawer__footer) { flex: 0 0 auto; }
.opl-drawer-tabs { flex: 0 0 auto; min-width: 0; --pdm-tabs-track: var(--pdm-surface); }
.opl-drawer-tabs > :deep(.el-tabs__header) { position: sticky; top: 0; z-index: 1; }
.opl-drawer-tabs--single > :deep(.el-tabs__header) { display: none; }
.opl-drawer-issue { display: flex; flex-direction: column; gap: 8px; }
.opl-drawer-tabs :deep(.quality-review) { overflow: visible; }
.opl-form { min-height: 0; flex: 0 0 auto; display: grid; grid-template-rows: auto auto auto auto; gap: 8px; }
.opl-project-fields { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr); gap: 12px; }
.opl-form-grid { grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 8px; }
.opl-form :deep(.el-form-item) { min-width: 0; min-height: 0; margin-bottom: 0; display: flex; flex-direction: column; }
.opl-form :deep(.el-form-item__label) { padding: 0; margin-bottom: 4px; height: auto; line-height: 20px; }
.opl-form :deep(.el-form-item__content) { min-width: 0; min-height: 0; flex: 1; }
.opl-form :deep(.el-textarea) { height: 60px; }
.opl-form :deep(.el-textarea__inner) { height: 60px; min-height: 60px !important; resize: none; }
.opl-form :deep(.el-select), .opl-form :deep(.el-input) { min-width: 0; width: 100%; }
.opl-upload { flex: 0 0 auto; min-height: 0; gap: 6px; }
.opl-file-picker { padding: 8px; gap: 6px; }
.opl-meta { flex: 0 0 auto; margin: 0; font-size: 11px; }
.opl-release-history{flex:0 1 auto;min-height:90px;display:flex;flex-direction:column;gap:4px}.opl-release-history>p{margin:0;color:var(--pdm-muted);font-size:11px}.opl-release-scroll{min-height:0;max-height:180px;overflow:auto}.opl-release-history table{width:100%;border-collapse:collapse;table-layout:fixed}.opl-release-history th,.opl-release-history td{padding:6px;border:1px solid var(--pdm-border);text-align:center;overflow-wrap:anywhere}.opl-release-history th:first-child{width:40%}.opl-release-history th{position:sticky;top:0;background:var(--pdm-surface-soft)}
</style>
