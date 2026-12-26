<script setup lang="ts">
import { orderProjectList } from '../projectOrder'
import DepartmentName from './DepartmentName.vue'
import PersonName from './PersonName.vue'
import { useUserDisplayName as usePersonDisplayName } from '../userDisplay'
const displayUserName = usePersonDisplayName()
import UserSelect from './UserSelect'
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, useId, watch } from 'vue'
import { ChevronLeft, ChevronRight, Download, Plus, RefreshCw } from '@lucide/vue'
import { ElMessageBox } from 'element-plus'
import { ElMessage } from '../statusMessage'
import { userErrorMessage } from '../userErrorMessage'
import { rememberedTab } from '../pagePreference'
import WorkHoursCompliance from './WorkHoursCompliance.vue'
import WorkHoursDailyChart from './WorkHoursDailyChart.vue'
import WorkHoursPicker from './WorkHoursPicker.vue'
import '../styles/work-hours-calendar-cards.css'
import { moveWorkHoursDay, PdmApiError, readWorkHours, readWorkHoursHistory, saveWorkHours } from '../api'
import { chinaToday, monthDays, shiftMonth } from '../projectCalendar'
import { addDays } from '../projectWorkbench'
import { loadGlobalStatusContent } from '../globalStatusContent'
import { downloadProcurementWorkbook } from '../procurementWorkbook'
import { appendWorkHoursDay, dateRange, defaultWorkHourEntryHours, departmentPeople, hoursOn, maxWorkHourProjectsPerDay, maxWorkHoursPerDay, reportRows, validateHours, weekDates, workHourStep, workingDay, workHoursDepartmentTree, workHoursProjectTree } from '../workHours'
import type { HolidayMap, WorkHourEntry, WorkHourInput, WorkHourRevision, WorkHoursProject, WorkHoursProjectNode, WorkHoursReportRow, WorkHoursView } from '../workHours'

const props = defineProps<{ token: string; companyId: string; active: boolean; mobile?: boolean; initialProjectId?: string; settingsRevision?: number; canViewReport?: boolean }>()
const emit = defineEmits<{ changed: [] }>()
const workHoursRoot = ref<HTMLElement>(), calendarMenuElement = ref<HTMLElement>()
const operationContext = () => JSON.stringify([props.companyId, props.token])
const failure = (cause: unknown, fallback: string) => cause instanceof Error ? userErrorMessage(cause.message) : fallback
const tab = props.mobile ? ref('entry') : rememberedTab('work-hours.tab', 'entry', ['entry','report'])
const mode = props.mobile ? ref('calendar') : rememberedTab('work-hours.mode', 'calendar', ['calendar','week'])
const own = ref<WorkHoursView>(), report = ref<WorkHoursView>()
const selected = ref(chinaToday()), month = ref(selected.value.slice(0, 7) + '-01')
const loading = ref(false), reporting = ref(false), saving = ref(false), error = ref('')
const canSubmit = computed(() => own.value?.canSubmit === true)
const editDisabled = computed(() => !canSubmit.value || saving.value || loading.value)
const submissionBlock = computed(() => own.value && !canSubmit.value
  ? own.value.submissionBlockReason || '暂未确认工时填报资格，请刷新后重试。'
  : '')
const holidays = ref<HolidayMap>(new Map()), calendarReady = ref(false), calendarError = ref('')
const today = computed(() => own.value?.today ?? chinaToday())
const entries = computed(() => own.value?.sheets.flatMap(x => x.entries) ?? [])
const filledDates = computed(() => new Set(entries.value.map(entry => entry.date)))
const days = computed(() => monthDays(month.value)), week = computed(() => weekDates(selected.value))
const monthEnd = computed(() => addDays(shiftMonth(month.value, 1), -1))
const monthEntries = computed(() => entries.value.filter(x => x.date >= month.value && x.date <= monthEnd.value))
const monthHours = computed(() => monthEntries.value.reduce((n, x) => n + x.hours, 0))
const ownChecks = computed(() => own.value?.compliance?.find(x => x.username.toLowerCase() === own.value?.username.toLowerCase())?.days ?? [])
const missed = computed(() => ownChecks.value.filter(x => x.date >= month.value && x.date <= monthEnd.value && x.status === '未填写').map(x => x.date))
const incomplete = computed(() => ownChecks.value.filter(x => x.date >= month.value && x.date <= monthEnd.value && x.status === '填写不完整').map(x => x.date))
const daily = computed(() => entries.value.filter(x => x.date === selected.value))
const defaultLocation = '厂内'
const locations = [defaultLocation, '厂外'] as const
const locationGroup = `work-hours-location-${useId()}`
const editing = ref(''), form = reactive({ projectId: '', location: defaultLocation, hours: defaultWorkHourEntryHours as number | '' }), formBaseline = ref('')
const mobileExtraRows = ref<{ key: number; projectId: string; hours: number }[]>([])
const mobileRows = computed(() => [form, ...mobileExtraRows.value])
const mobileQuickHours = [2, 4, 6, 8, 10]
const mobileDateLabel = computed(() => selected.value.replace(/^(\d{4})-0?(\d+)-0?(\d+)$/, '$1年$2月$3日'))
const formDirty = computed(() => JSON.stringify(form) !== formBaseline.value)
let rowSequence = 0, ownGeneration = 0, reportGeneration = 0, loadedSettingsRevision = props.settingsRevision
type WeekRow = { key: number; projectId: string; location: string; values: Record<string, number | string> }
const rows = ref<WeekRow[]>([]), weekBaseline = ref('')
const weekDirty = computed(() => JSON.stringify(rows.value) !== weekBaseline.value)
const dirty = computed(() => canSubmit.value && (formDirty.value || weekDirty.value))
const allProjects = computed(() => {
  const result = new Map<string, WorkHoursProject>((own.value?.projects ?? []).map(x => [x.id, x]))
  for (const entry of entries.value) if (!result.has(entry.projectId)) result.set(entry.projectId, { id: entry.projectId, code: entry.projectCode, name: entry.projectName,
    rootProjectId: entry.rootProjectId, rootProjectCode: entry.rootProjectCode, rootProjectName: entry.rootProjectName })
  return orderProjectList([...result.values()])
})
const recent = computed(() => [...new Set([...entries.value].sort((a, b) => b.date.localeCompare(a.date)).map(x => x.projectId))].filter(id => fillableProjects.value.has(id)).slice(0, 5).map(id => allProjects.value.find(x => x.id === id)!).filter(Boolean))
const selectedProject = computed(() => allProjects.value.find(project => project.id === form.projectId))
const projectName = computed(() => selectedProject.value?.name ?? (props.mobile ? '' : '选择项目后自动带出'))
const projectTree = computed(() => workHoursProjectTree(orderProjectList(own.value?.projects ?? [])))
const projectLabelCache = computed(() => allProjects.value.map(project => ({ value: project.id, label: `${project.code} · ${project.name}` })))
const fillableProjects = computed(() => new Set(projectTree.value.flatMap(node => node.children?.map(child => child.value) ?? [node.value])))
function syncMobileEntry(row: { projectId: string; hours: number | '' }) {
  if (!props.mobile || saving.value) return
  const entry = daily.value.find(item => item.projectId === row.projectId && item.location === form.location)
  if (entry) row.hours = entry.hours
}
function syncMobileEntries() { if (props.mobile) mobileRows.value.forEach(syncMobileEntry) }
watch(() => form.projectId, () => syncMobileEntry(form))
watch(() => form.location, syncMobileEntries)
function addMobileProject() {
  if (!editDisabled.value && mobileRows.value.length < maxWorkHourProjectsPerDay)
    mobileExtraRows.value.push({ key: ++rowSequence, projectId: '', hours: defaultWorkHourEntryHours })
}
let prefilledProjectId = ''
function prefillProject() {
  const id = props.initialProjectId
  if (!props.mobile || !id || id === prefilledProjectId || !canSubmit.value || dirty.value || !fillableProjects.value.has(id)) return
  form.projectId = id; prefilledProjectId = id
}
watch(() => props.initialProjectId, prefillProject)
defineExpose({
  canLeave: () => props.mobile || (!dirty.value && !saving.value),
  prefill: (projectId: string) => { if (canSubmit.value && !dirty.value && fillableProjects.value.has(projectId)) form.projectId = projectId },
})
const number = (value: number) => value.toLocaleString('zh-CN', { maximumFractionDigits: 1 })
const total = (items: WorkHourInput[]) => items.reduce((n, x) => n + x.hours, 0)
function visibleDayStatus(day: string) {
  const check = ownChecks.value.find(x => x.date === day)
  if (check?.status === '已豁免') return '已豁免'
  if (check?.status === '未填写') return '未填'
  if (check?.status === '填写不完整') return '待核对'
  return canSubmit.value && day === today.value && !hoursOn(entries.value, day) ? '待填写' : ''
}
function resetForm(entry?: WorkHourEntry) {
  editing.value = entry?.id ?? ''
  Object.assign(form, { projectId: entry?.projectId ?? '', location: entry?.location ?? defaultLocation, hours: entry?.hours ?? defaultWorkHourEntryHours })
  if (props.mobile) mobileExtraRows.value = []
  formBaseline.value = JSON.stringify(form)
}

function cancelDayEdit() {
  resetForm(daily.value.find(entry => entry.id === editing.value))
}
function makeRow(projectId = '', location = defaultLocation): WeekRow { return { key: ++rowSequence, projectId, location, values: Object.fromEntries(week.value.map(day => [day, ''])) } }
function resetWeek() {
  const result: WeekRow[] = []
  for (const entry of entries.value.filter(x => week.value.includes(x.date))) {
    let row = result.find(x => x.projectId === entry.projectId && x.location === entry.location)
    if (!row) { row = makeRow(entry.projectId, entry.location); result.push(row) }
    row.values[entry.date] = entry.hours
  }
  rows.value = result.length ? result : [makeRow()]
  weekBaseline.value = JSON.stringify(rows.value)
}
function mayLeave() {
  if (props.mobile) return !saving.value
  if (dirty.value) { ElMessage.warning('有未保存的工时，请先保存或取消修改。'); return false }
  return !saving.value
}
async function loadOwn() {
  const generation = ++ownGeneration
  loading.value = true; error.value = ''
  try {
    const result = await readWorkHours(days.value[0]!, days.value.at(-1)!, false, props.token)
    if (generation !== ownGeneration) return
    const preserveMobileForm = props.mobile && !!own.value
    own.value = result
    loadedSettingsRevision = props.settingsRevision
    if (!preserveMobileForm) resetForm()
    if (!props.mobile) resetWeek()
    prefillProject(); syncMobileEntries(); emit('changed')
    if (tab.value === 'report' && !report.value) await loadReport()
  } catch (cause) { if (generation === ownGeneration) error.value = failure(cause, '工时读取失败，请检查网络后刷新重试。') }
  finally { if (generation === ownGeneration) loading.value = false }
}
async function selectDay(day: string) {
  if (!mayLeave()) return
  selected.value = day
  if (month.value.slice(0, 7) !== day.slice(0, 7)) { month.value = day.slice(0, 7) + '-01'; await loadOwn() }
  else { if (!props.mobile) { resetForm(daily.value[0]); resetWeek() }; syncMobileEntries() }
}
function selectMobileDay(event: Event) {
  const input = event.target as HTMLInputElement
  if (!input.value || input.value > today.value) { input.value = selected.value; ElMessage.warning('请选择今天或之前的日期。'); return }
  void selectDay(input.value)
}
async function move(offset: number) {
  if (!mayLeave()) return
  if (mode.value === 'week') await selectDay(addDays(selected.value, offset * 7))
  else { month.value = shiftMonth(month.value, offset); selected.value = month.value; await loadOwn() }
}
function changeMode(value: typeof mode.value) { if (value === mode.value || !mayLeave()) return; mode.value = value; resetWeek() }
async function changeTab(value: typeof tab.value) {
  if ((value === 'report' && !props.canViewReport) || value === tab.value || !mayLeave()) return
  tab.value = value
  if (value === 'report') await loadReport()
}
async function handleWriteFailure(cause: unknown, fallback: string, context: string) {
  if (context !== operationContext()) return
  ElMessage.error(failure(cause, fallback))
  if (!(cause instanceof PdmApiError) || ![403, 409].includes(cause.status)) return
  const date = selected.value
  try {
    const current = await readWorkHours(date, date, false, props.token, true)
    if (context === operationContext() && own.value) {
      own.value.canSubmit = current.canSubmit
      own.value.submissionBlockReason = current.submissionBlockReason
    }
  } catch {
    if (cause.status === 403 && context === operationContext() && own.value) {
      own.value.canSubmit = false
      own.value.submissionBlockReason = failure(cause, fallback)
    }
  }
}
async function persist(from: string, to: string, values: WorkHourInput[]) {
  if (editDisabled.value || !own.value) return false
  const message = validateHours(values)
  if (message) { ElMessage.warning(message); return false }
  const context = operationContext()
  saving.value = true
  try {
    await saveWorkHours({ from, to, entries: values, versions: own.value.sheets.filter(x => x.month >= from.slice(0, 7) && x.month <= to.slice(0, 7)).map(x => ({ month: x.month, rowVersion: x.rowVersion })) }, props.token)
    if (context !== operationContext()) return false
    if (!props.mobile) resetForm()
    weekBaseline.value = JSON.stringify(rows.value)
    await loadOwn()
    if (props.mobile) formBaseline.value = JSON.stringify(form)
    ElMessage.success(props.mobile ? '工时已保存。' : '工时已保存并计入汇总。')
    return true
  } catch (cause) { await handleWriteFailure(cause, '工时保存失败，填写内容已保留，请稍后重试。', context); return false }
  finally { saving.value = false }
}
async function saveDay() {
  const date = selected.value
  const context = operationContext()
  const continueWithNewEntry = !props.mobile && !editing.value
  const drafts = props.mobile ? mobileRows.value : [form]
  const unchanged = daily.value.filter(entry => props.mobile
    ? entry.location !== form.location || !drafts.some(row => row.projectId === entry.projectId)
    : entry.id !== editing.value)
  const values: WorkHourInput[] = unchanged.map(({ date, projectId, location, hours }) => ({ date, projectId, location, hours }))
  for (const row of drafts) values.push({ date, projectId: row.projectId, location: form.location, hours: Number(row.hours) })
  if (await persist(date, date, values) && continueWithNewEntry && selected.value === date && operationContext() === context) {
    resetForm()
  }
}
async function removeDay(entry: WorkHourEntry) {
  if (!mayLeave()) return
  try { await ElMessageBox.confirm(`确认删除 ${entry.projectCode} 的 ${number(entry.hours)} 小时工时？删除记录仍保留在修改历史中。`, '删除工时', { confirmButtonText: '确认删除', cancelButtonText: '取消', type: 'warning' }) }
  catch { return }
  await persist(selected.value, selected.value, daily.value.filter(x => x.id !== entry.id))
}
const weekInputs = computed<WorkHourInput[]>(() => rows.value.flatMap(row => week.value.filter(day => row.values[day] !== '' && Number(row.values[day]) !== 0).map(date => ({ date, projectId: row.projectId, location: row.location, hours: Number(row.values[date]) }))))
async function saveWeek() {
  if (week.value[0]! > today.value) return ElMessage.warning('实际工时不能填写未来日期。')
  await persist(week.value[0]!, week.value.at(-1)! > today.value ? today.value : week.value.at(-1)!, weekInputs.value)
}
function cancelChanges() { resetForm(); resetWeek() }
const copyOpen = ref(false), copyEntries = ref<WorkHourInput[]>([]), copyDate = ref('')
const copyingPrevious = ref(false)
type DaySnapshot = { context: string; companyId: string; date: string; rowVersion: number; entries: WorkHourInput[]; projects: WorkHoursProject[]; mode: 'copy' | 'cut' }
const dayClipboard = ref<DaySnapshot>(), transferSource = ref<DaySnapshot>()
const copyMode = ref<'copy' | 'cut'>('copy'), copyTarget = ref('')
const dragSource = ref<DaySnapshot>(), dropTarget = ref('')
let calendarPointer: { id: number; button: HTMLButtonElement; date: string; x: number; y: number } | undefined
let suppressDayClick = false
const landingDay = ref('')
const highlightedDrop = ref<DaySnapshot>()
let landingTimer: ReturnType<typeof setTimeout>
let highlightTimer: ReturnType<typeof setTimeout>
function resetDropFeedback() {
  clearTimeout(landingTimer)
  clearTimeout(highlightTimer)
  landingDay.value = ''
  highlightedDrop.value = undefined
}
onBeforeUnmount(resetDropFeedback)
watch(() => [props.token, props.companyId, props.active], resetDropFeedback)
const calendarMenu = ref<{ date: string; left: number; top: number }>()
const copiedDayEntries = computed(() => appendWorkHoursDay(daily.value, copyEntries.value, selected.value))
function persistCopiedDay(date: string, values: WorkHourInput[]) {
  return persist(date, date, appendWorkHoursDay(daily.value, values, date))
}
function daySnapshot(date: string, mode: DaySnapshot['mode']): DaySnapshot {
  const values = entries.value.filter(entry => entry.date === date)
  return { context: operationContext(), companyId: props.companyId, date, mode,
    rowVersion: own.value?.sheets.find(sheet => sheet.month === date.slice(0, 7))?.rowVersion ?? 0,
    entries: values.map(entry => ({ date, projectId: entry.projectId, location: entry.location, hours: entry.hours })),
    projects: allProjects.value.filter(project => values.some(entry => entry.projectId === project.id)).map(project => ({ ...project })) }
}
function canCopyDate(date: string) { return !editDisabled.value && !dirty.value && date <= today.value && hoursOn(entries.value, date) > 0 }
function copyCalendarDay(date: string, mode: DaySnapshot['mode']) {
  if (!mayLeave() || !canCopyDate(date)) return
  dayClipboard.value = daySnapshot(date, mode)
  ElMessage.success(mode === 'cut' ? '已标记剪切，请选择目标日期粘贴；确认前源记录仍保留。' : '已复制当日工时，请选择其他日期后粘贴。')
}
async function prepareDayPaste(source: DaySnapshot, date: string, saveImmediately = false) {
  if (editDisabled.value || !mayLeave() || !own.value || source.context !== operationContext()) return
  if (date > today.value) return ElMessage.warning('实际工时不能填写未来日期。')
  if (date === source.date) return ElMessage.warning('请选择其他日期粘贴工时。')
  if (selected.value !== date) await selectDay(date)
  if (!props.active || source.context !== operationContext() || selected.value !== date || !own.value || loading.value || error.value || !mayLeave()) return
  const values = source.entries.map(entry => ({ ...entry, date }))
  if (saveImmediately) {
    const saved = await persistCopiedDay(date, values)
    if (saved && !error.value && source.context === operationContext() && selected.value === date) {
      highlightedDrop.value = { ...source, date }
      highlightTimer = setTimeout(() => { highlightedDrop.value = undefined }, 950)
    }
    return
  }
  copyEntries.value = values
  for (const project of source.projects) if (!own.value.projects.some(item => item.id === project.id)) own.value.projects.push({ ...project })
  copyDate.value = source.date; copyTarget.value = date; copyMode.value = source.mode; transferSource.value = source; copyOpen.value = true
}
async function removeCalendarDay(date: string) {
  if (!mayLeave() || !canCopyDate(date)) return
  const source = daySnapshot(date, 'copy')
  try { await ElMessageBox.confirm(`确认删除 ${date} 的全部 ${source.entries.length} 条工时（共 ${number(total(source.entries))} 小时）？修改历史仍保留。`, '删除当日工时', { confirmButtonText: '确认删除', cancelButtonText: '取消', type: 'warning' }) }
  catch { return }
  if (source.context !== operationContext() || !mayLeave()) return
  if (source.rowVersion !== own.value?.sheets.find(sheet => sheet.month === date.slice(0, 7))?.rowVersion) return ElMessage.warning('工时已更新，请重新选择日期操作。')
  if (await persist(date, date, [])) { if (dayClipboard.value?.mode === 'cut' && dayClipboard.value.date === date) dayClipboard.value = undefined }
}
function clearDrag() {
  const pointer = calendarPointer
  calendarPointer = undefined
  dragSource.value = undefined
  dropTarget.value = ''
  if (pointer?.button.hasPointerCapture?.(pointer.id)) pointer.button.releasePointerCapture(pointer.id)
}
onBeforeUnmount(clearDrag)
function beginCalendarPointer(event: PointerEvent, date: string) {
  if (!event.isPrimary || event.button !== 0) return
  suppressDayClick = false
  if (event.pointerType === 'touch' || !canCopyDate(date) || copyOpen.value) return
  const button = event.currentTarget as HTMLButtonElement
  calendarPointer = { id: event.pointerId, button, date, x: event.clientX, y: event.clientY }
  button.setPointerCapture?.(event.pointerId)
}
function calendarDateAt(event: PointerEvent) {
  const button = document.elementFromPoint(event.clientX, event.clientY)?.closest<HTMLButtonElement>('button[data-work-hours-date]')
  return button && (event.currentTarget as HTMLElement).contains(button) ? button.dataset.workHoursDate ?? '' : ''
}
function canDropDate(date: string) { return !!dragSource.value && dragSource.value.context === operationContext() && !editDisabled.value && !dirty.value && !copyOpen.value && date <= today.value && date !== dragSource.value.date }
function moveCalendarPointer(event: PointerEvent) {
  const pointer = calendarPointer
  if (!pointer || pointer.id !== event.pointerId) return
  if (!dragSource.value) {
    if (Math.hypot(event.clientX - pointer.x, event.clientY - pointer.y) < 6) return
    if (!canCopyDate(pointer.date) || copyOpen.value) { clearDrag(); return }
    resetDropFeedback()
    calendarMenu.value = undefined
    dragSource.value = daySnapshot(pointer.date, 'copy')
    suppressDayClick = true
  }
  event.preventDefault()
  const date = calendarDateAt(event)
  dropTarget.value = date && canDropDate(date) ? date : ''
}
function cancelCalendarPointer(event: PointerEvent) {
  if (calendarPointer?.id === event.pointerId) clearDrag()
}
function finishCalendarPointer(event: PointerEvent) {
  if (calendarPointer?.id !== event.pointerId) return
  const source = dragSource.value
  const date = source ? calendarDateAt(event) : ''
  const allowed = date && canDropDate(date)
  clearDrag()
  if (!source || !allowed) return
  landingDay.value = date
  landingTimer = setTimeout(() => { landingDay.value = '' }, 300)
  void prepareDayPaste(source, date, true)
}
function selectCalendarDay(event: MouseEvent, date: string) {
  if (event.detail && suppressDayClick) { suppressDayClick = false; return }
  void selectDay(date)
}
async function showCalendarMenu(event: MouseEvent, date: string) {
  if (editDisabled.value) return
  event.preventDefault(); if (!mayLeave() || copyOpen.value) return
  const context = operationContext(), bounds = (event.currentTarget as HTMLElement).getBoundingClientRect()
  await selectDay(date)
  if (context !== operationContext() || selected.value !== date || error.value) return
  calendarMenu.value = { date, left: Math.max(0, Math.min(event.clientX || bounds.left, window.innerWidth - 164)), top: Math.max(0, Math.min(event.clientY || bounds.bottom, window.innerHeight - 182)) }
  await nextTick(); calendarMenuElement.value?.focus({ preventScroll: true })
}
function dismissCalendarMenu(event: Event) {
  if (!(event.target instanceof Node && calendarMenuElement.value?.contains(event.target))) calendarMenu.value = undefined
}
function menuKeys(event: KeyboardEvent) {
  if (event.key === 'Escape') { event.preventDefault(); const date = calendarMenu.value?.date; calendarMenu.value = undefined; workHoursRoot.value?.querySelector<HTMLButtonElement>(`[data-work-hours-date="${date}"]`)?.focus({ preventScroll: true }); return }
  if (!['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key)) return
  event.preventDefault(); const items = [...(calendarMenuElement.value?.querySelectorAll<HTMLButtonElement>('button:not(:disabled)') ?? [])], index = items.indexOf(document.activeElement as HTMLButtonElement)
  const next = event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1 : (index + (event.key === 'ArrowUp' ? -1 : 1) + items.length) % items.length
  items[next]?.focus({ preventScroll: true })
}
function calendarAction(action: 'copy' | 'cut' | 'paste' | 'delete') {
  const date = calendarMenu.value?.date; calendarMenu.value = undefined; if (!date) return
  workHoursRoot.value?.querySelector<HTMLButtonElement>(`[data-work-hours-date="${date}"]`)?.focus({ preventScroll: true })
  if (action === 'copy' || action === 'cut') copyCalendarDay(date, action)
  else if (action === 'paste' && dayClipboard.value) void prepareDayPaste(dayClipboard.value, date)
  else if (action === 'delete') void removeCalendarDay(date)
}
async function copyPreviousDay() {
  if (copyingPrevious.value || editDisabled.value || !mayLeave()) return
  const context = operationContext(), date = selected.value
  if (date > today.value) return ElMessage.warning('实际工时不能填写未来日期。')
  let previous = addDays(date, -1)
  while (!workingDay(previous, holidays.value)) previous = addDays(previous, -1)
  copyingPrevious.value = true
  try {
    const source = await readWorkHours(previous, previous, false, props.token)
    if (context !== operationContext() || date !== selected.value || !props.active || loading.value || !mayLeave()) return
    const values = source.sheets.flatMap(sheet => sheet.entries).filter(entry => entry.date === previous)
    if (!values.length) return ElMessage.warning('上一工作日没有可复制的工时记录。')
    await persistCopiedDay(date, values)
  } catch (cause) {
    if (context === operationContext() && date === selected.value && props.active)
      ElMessage.error(failure(cause, '上一工作日工时读取失败，请稍后重试。'))
  } finally { copyingPrevious.value = false }
}
async function saveCopied() {
  if (!copyOpen.value || editDisabled.value || !copyEntries.value.length || copyTarget.value !== selected.value) return
  const invalid = copyEntries.value.map(entry => validateHours([entry])).find(Boolean) || validateHours(copiedDayEntries.value)
  if (invalid) return ElMessage.warning(invalid)
  if (copyMode.value === 'copy') { if (await persist(selected.value, selected.value, copiedDayEntries.value)) copyOpen.value = false; return }
  const source = transferSource.value, context = operationContext()
  if (!source || source.context !== context) return
  const target = copyTarget.value
  saving.value = true
  try {
    await moveWorkHoursDay({ companyId: props.companyId, sourceDate: source.date, targetDate: target,
      sourceRowVersion: source.rowVersion, targetRowVersion: own.value?.sheets.find(sheet => sheet.month === target.slice(0, 7))?.rowVersion ?? 0 }, props.token)
    if (context !== operationContext()) return
    copyOpen.value = false; dayClipboard.value = undefined; transferSource.value = undefined
    await loadOwn(); ElMessage.success('工时已移动到目标日期，源日期记录已移除并保留修改历史。')
  } catch (cause) { await handleWriteFailure(cause, '剪切工时未完成，请刷新核对后重试。', context) }
  finally { saving.value = false }
}
function copyWeekProjects() {
  if (editDisabled.value) return
  if (weekDirty.value) return ElMessage.warning('请先保存或取消本周修改。')
  const context = `${props.companyId}|${props.token}|${selected.value}`
  const sourceWeek = weekDates(addDays(selected.value, -7))
  void readWorkHours(sourceWeek[0]!, sourceWeek.at(-1)!, false, props.token).then(source => {
    if (context !== `${props.companyId}|${props.token}|${selected.value}` || weekDirty.value || editDisabled.value) return
    const all = source.sheets.flatMap(x => x.entries).filter(x => sourceWeek.includes(x.date))
    const added = new Set(rows.value.filter(x => x.projectId).map(x => `${x.projectId}/${x.location}`))
    for (const entry of all) {
      const key = `${entry.projectId}/${entry.location}`
      if (added.has(key)) continue
      if (!allProjects.value.some(x => x.id === entry.projectId)) continue
      rows.value.push(makeRow(entry.projectId, entry.location)); added.add(key)
    }
    rows.value = rows.value.filter(x => x.projectId)
    if (!rows.value.length) { resetWeek(); ElMessage.warning('上周没有可复用的项目。') }
    else ElMessage.success('已复制项目行，请填写本周工时；未复制上周时数。')
  }).catch(cause => ElMessage.error(failure(cause, '上周项目读取失败，请重试。')))
}

let reportInitialized = false
const filter = reactive({ from: month.value, to: selected.value === month.value ? selected.value : addDays(selected.value,-1), username: '', department: '', projectId: '', location: '' })
const reportDateRange = computed<string[] | null>({
  get: () => filter.from && filter.to ? [filter.from, filter.to] : null,
  set: value => { filter.from = value?.[0] ?? ''; filter.to = value?.[1] ?? '' },
})
watch(() => [filter.from, filter.to], () => { reportGeneration++; report.value = undefined }, { flush: 'sync' })
const reportMode = rememberedTab('work-hours.report', 'people', ['people','projects','details'])
const filtered = computed(() => report.value ? reportRows(report.value, filter.from, filter.to, filter.username, filter.department, filter.projectId, filter.location) : [])
const reportProjects = computed(() => {
  const projects = new Map<string, { id: string; code: string; name: string; rootProjectId?: string }>()
  for (const sheet of report.value?.sheets ?? []) for (const entry of sheet.entries) {
    projects.set(entry.rootProjectId, { id: entry.rootProjectId, code: entry.rootProjectCode, name: entry.rootProjectName })
    projects.set(entry.projectId, { id: entry.projectId, code: entry.projectCode, name: entry.projectName, rootProjectId: entry.rootProjectId })
  }
  for (const p of report.value?.projects ?? []) projects.set(p.id, p)
  return orderProjectList([...projects.values()])
})
const departmentTree = computed(() => report.value ? workHoursDepartmentTree(report.value) : [])
const personnelOptions = computed(() => report.value ? departmentPeople(report.value, filter.department) : [])
const reportPeople = computed(() => personnelOptions.value.filter(p => !filter.username || p.username === filter.username))
watch([() => filter.department, report], () => {
  if (report.value && filter.username && !personnelOptions.value.some(p => p.username === filter.username)) filter.username = ''
}, {flush:'sync'})
function personMissed(username: string) {
  return report.value?.compliance?.find(x => x.username.toLowerCase() === username.toLowerCase())?.days.filter(x => x.status === '未填写').map(x => x.date) ?? []
}
const peopleSummary = computed(() => reportPeople.value.map(person => {
  const values = filtered.value.filter(x => x.person.username === person.username).map(x => x.entry)
  return { person, hours: total(values), inside: total(values.filter(x => x.location === '厂内')), outside: total(values.filter(x => x.location === '厂外')),
    days: new Set(values.map(x => x.date)).size, missed: personMissed(person.username) }
}))
const projectSummary = computed(() => {
  const map = new Map<string, { id: string; code: string; name: string; hours: number; inside: number; outside: number; children: Set<string>; people: Set<string> }>()
  for (const row of filtered.value) {
    const e = row.entry
    const p = map.get(e.rootProjectId) ?? { id: e.rootProjectId, code: e.rootProjectCode, name: e.rootProjectName, hours: 0, inside: 0, outside: 0, children: new Set<string>(), people: new Set<string>() }
    p.hours += e.hours; p[e.location === '厂内' ? 'inside' : 'outside'] += e.hours; p.children.add(e.projectId); p.people.add(row.person.username); map.set(p.id, p)
  }
  return [...map.values()].sort((a, b) => b.hours - a.hours)
})
const chartDays = computed(() => dateRange(filter.from, filter.to).map(date => {
  const rows = filtered.value.filter(x => x.entry.date === date)
  return { date, inside: total(rows.filter(x => x.entry.location === '厂内').map(x => x.entry)), outside: total(rows.filter(x => x.entry.location === '厂外').map(x => x.entry)) }
}))

const projectChartDays = computed(() => projectSummary.value.map(project => ({ date: project.id, label: project.code, description: `${project.code} · ${project.name}`, inside: project.inside, outside: project.outside })))
function showProjectChartDetails(id: string) {
  const project = projectSummary.value.find(item => item.id === id)
  if (project) showDetails(`${project.code} · ${project.name}`, filtered.value.filter(row => row.entry.rootProjectId === id))
}
async function loadReport() {
  if (!props.canViewReport) return
  if (!filter.from || !filter.to) return ElMessage.warning('请选择起止日期。')
  const generation = ++reportGeneration
  reporting.value = true; error.value = ''
  try {
    const value = await readWorkHours(filter.from, filter.to, true, props.token)
    if (generation === reportGeneration) {
      report.value = value
      if (!reportInitialized) { filter.department = (value.defaultDepartmentId === undefined ? value.defaultDepartment : value.defaultDepartmentId) || ''; reportInitialized = true }
      if (value.participatingDepartmentIds && filter.department && !value.participatingDepartmentIds.includes(filter.department)) filter.department = ''
    }
  }
  catch (cause) { if (generation === reportGeneration) { report.value = undefined; error.value = failure(cause, '汇总读取失败，请调整日期或稍后重试。') } }
  finally { if (generation === reportGeneration) reporting.value = false }
}
const detailOpen = ref(false), detailTitle = ref(''), detailRows = ref<WorkHoursReportRow[]>([])
watch([() => props.canViewReport, tab], ([allowed, selectedTab]) => {
  if (allowed) return
  reportGeneration++
  report.value = undefined
  reporting.value = false
  detailOpen.value = false
  detailRows.value = []
  if (selectedTab === 'report') {
    tab.value = 'entry'
    error.value = ''
  }
}, { immediate: true })
async function managementChanged() { await loadOwn(); if (tab.value === 'report') await loadReport(); else report.value = undefined }
function showDetails(label: string, rows: WorkHoursReportRow[]) { detailTitle.value = label; detailRows.value = rows; detailOpen.value = true }
const historyOpen = ref(false), history = ref<WorkHourRevision[]>([]), historyLoading = ref(false)
async function showHistory() {
  const context = `${props.companyId}|${props.token}|${month.value}`
  historyOpen.value = true; historyLoading.value = true; history.value = []
  try { const result = await readWorkHoursHistory(month.value.slice(0, 7), props.token); if (context === `${props.companyId}|${props.token}|${month.value}`) history.value = result.reverse() }
  catch (cause) { ElMessage.error(failure(cause, '修改记录读取失败，请稍后重试。')) }
  finally { historyLoading.value = false }
}
function exportReport() {
  if (!report.value) return
  let headers: string[], values: (string | number)[][]
  if (reportMode.value === 'people') {
    headers = ['人员', '部门／事业部', '已填天数', '工时合计', '厂内工时', '厂外工时', '整日未填工作日', '未填日期']
    values = peopleSummary.value.map(x => [x.person.displayName, x.person.department, x.days, x.hours, x.inside, x.outside, x.missed.length, x.missed.join('、')])
  } else if (reportMode.value === 'projects') {
    headers = ['主项目号', '项目名称', '投入工时', '厂内工时', '厂外工时', '填报人数', '项目及子项目数']
    values = projectSummary.value.map(x => [x.code, x.name, x.hours, x.inside, x.outside, x.people.size, x.children.size])
  } else {
    headers = ['日期', '人员', '部门／事业部', '所在地', '工时数', '项目号', '项目名称', '所属主项目']
    values = filtered.value.map(x => [x.entry.date, x.person.displayName, x.person.department, x.entry.location, x.entry.hours, x.entry.projectCode, x.entry.projectName, x.entry.rootProjectCode])
  }
  try { downloadProcurementWorkbook(`工时汇总_${filter.from}_${filter.to}.xlsx`, headers, values, '工时汇总', { title: '工时汇总报表', company: 'UPTON', scope: `${report.value.scope} · ${filter.from}至${filter.to}`, versionLabel: '报表类型', version: reportMode.value === 'people' ? '人员汇总' : reportMode.value === 'projects' ? '项目汇总' : '填报明细', exportedAt: new Date().toISOString(), exportedBy: report.value.displayName,
    notes: '子项目上卷不重复累计；整日未填按全部项目工时核对，不随项目或所在地筛选变化。', fields: [] }) }
  catch { ElMessage.error('报表导出失败，请检查浏览器下载权限后重试。') }
}
function beforeUnload(event: BeforeUnloadEvent) { if (!props.mobile && dirty.value) { event.preventDefault(); event.returnValue = '' } }
window.addEventListener('beforeunload', beforeUnload)
onBeforeUnmount(() => { ownGeneration++; reportGeneration++; window.removeEventListener('beforeunload', beforeUnload) })
onMounted(() => { document.addEventListener('pointerdown', dismissCalendarMenu); window.addEventListener('scroll', dismissCalendarMenu, true); window.addEventListener('resize', dismissCalendarMenu) })
onBeforeUnmount(() => { document.removeEventListener('pointerdown', dismissCalendarMenu); window.removeEventListener('scroll', dismissCalendarMenu, true); window.removeEventListener('resize', dismissCalendarMenu) })
watch(() => [props.token, props.companyId], () => { ownGeneration++; reportGeneration++; copyOpen.value = false; dayClipboard.value = undefined; transferSource.value = undefined; calendarMenu.value = undefined; clearDrag(); detailOpen.value = false; historyOpen.value = false; history.value = []; detailRows.value = []; copyEntries.value = []; own.value = undefined; report.value = undefined; reportInitialized = false; rows.value = []; weekBaseline.value = '[]'; resetForm(); selected.value = chinaToday(); month.value = selected.value.slice(0, 7) + '-01'; Object.assign(filter, { from: month.value, to: selected.value === month.value ? selected.value : addDays(selected.value,-1), username: '', department: '', projectId: '', location: '' }); if (props.active) void loadOwn() }, { immediate: true })
watch(() => props.active, active => { if (!active) { calendarMenu.value = undefined; clearDrag(); copyOpen.value = false }; if (active && (!own.value || loadedSettingsRevision !== props.settingsRevision) && !loading.value) void loadOwn() })
watch(canSubmit, allowed => {
  if (allowed) return
  calendarMenu.value = undefined; dayClipboard.value = undefined; transferSource.value = undefined; copyOpen.value = false; clearDrag()
})
watch(() => props.settingsRevision, () => { reportGeneration++; report.value = undefined; if (props.active && !dirty.value && !saving.value) void loadOwn() })
if (!props.mobile) void loadGlobalStatusContent().then(data => { holidays.value = new Map(data.holidayCalendars.flatMap(c => c.days.map(day => [day.date, day] as const))); calendarReady.value = true })
  .catch(() => { calendarError.value = '节假日标记暂时读取失败，仍可填写工时及查看服务端完整性检查，请刷新后重试。' })
</script>

<template>
  <section ref="workHoursRoot" class="work-hours" aria-label="工时管理" :aria-busy="loading || reporting || saving">
    <section v-if="mobile" class="wh-mobile-entry" aria-label="填报工时">
      <p v-if="error" class="wh-error" role="alert">{{ error }} <button :disabled="loading || saving" @click="loadOwn">重试</button></p>
      <p v-if="loading" role="status">正在读取工时…</p>
      <p v-if="submissionBlock" class="wh-note" role="status">{{ submissionBlock }}</p>
      <form novalidate @submit.prevent="saveDay">
        <fieldset class="wh-mobile-fields" :disabled="saving || loading || !own">
          <label>日期<span class="wh-mobile-date-control">
            <span aria-hidden="true">{{ mobileDateLabel }}</span>
            <input type="date" :value="selected" :max="today" required aria-label="填报日期" @change="selectMobileDay">
          </span></label>
          <div class="wh-location-control"><span>所在地</span><div class="wh-location-options" role="radiogroup" aria-label="所在地">
            <label v-for="location in locations" :key="location"><input v-model="form.location" type="radio" :name="locationGroup" :value="location" :disabled="editDisabled">{{ location }}</label>
          </div></div>
          <template v-for="(row, index) in mobileRows" :key="index === 0 ? 0 : mobileExtraRows[index - 1]!.key">
            <div v-if="index > 0" class="wh-mobile-row-heading wh-mobile-wide">
              <strong>项目 {{ index + 1 }}</strong>
              <button type="button" :disabled="editDisabled" :aria-label="`移除项目 ${index + 1}`" @click="mobileExtraRows.splice(index - 1, 1)">移除</button>
            </div>
            <label class="wh-mobile-wide">项目号
              <el-tree-select v-model="row.projectId" :data="projectTree" :cache-data="projectLabelCache" :render-after-expand="false" filterable :props="{ disabled: (node: WorkHoursProjectNode) => mobileRows.some(other => other !== row && other.projectId === node.value) }" placeholder="选择项目号" :aria-label="index ? `填报项目 ${index + 1}` : '填报项目'" :disabled="editDisabled || selected > today" @change="syncMobileEntry(row)" />
            </label>
            <label class="wh-mobile-wide">项目名称<input :value="allProjects.find(project => project.id === row.projectId)?.name || ''" readonly :aria-label="index ? `项目 ${index + 1} 名称` : '自动带出项目名称'"></label>
            <label class="wh-mobile-wide">工时数<input v-model.number="row.hours" type="number" min="0.5" max="24" step="0.5" required :aria-label="index ? `项目 ${index + 1} 工时数` : '工时数'" :disabled="editDisabled"></label>
            <div class="wh-mobile-quick-hours wh-mobile-wide" role="group" :aria-label="`项目 ${index + 1} 快速选择工时`">
              <button v-for="hours in mobileQuickHours" :key="hours" type="button" :aria-pressed="row.hours === hours" :disabled="editDisabled" @click="row.hours = hours">{{ hours }}小时</button>
            </div>
          </template>
          <div class="wh-mobile-row-heading wh-mobile-wide">
            <small>每天最多 3 个项目</small>
            <button type="button" :disabled="editDisabled || mobileRows.length >= maxWorkHourProjectsPerDay || mobileRows.some(row => !row.projectId)" @click="addMobileProject">添加项目</button>
          </div>
          <button type="submit" class="pdm-primary-action wh-mobile-wide" :disabled="editDisabled || mobileRows.some(row => !row.projectId) || selected > today">{{ saving ? '正在保存…' : '保存' }}</button>
        </fieldset>
      </form>
      <div v-if="submissionBlock" aria-label="当日记录">
        <p v-if="!daily.length" class="wh-note">当日暂无记录</p>
        <p v-for="entry in daily" :key="entry.id" class="wh-note">{{ entry.projectCode }} · {{ entry.projectName }} · {{ entry.location }} · {{ number(entry.hours) }} 小时</p>
      </div>
    </section>
    <template v-else>
    <div class="wh-tabs pdm-tabs" role="group" aria-label="工时页签"><button :aria-pressed="tab === 'entry'" :class="{ active: tab === 'entry' }" @click="changeTab('entry')">填报工时</button><button v-if="canViewReport" :aria-pressed="tab === 'report'" :class="{ active: tab === 'report' }" @click="changeTab('report')">汇总工时</button></div>
    <p v-if="error" class="wh-error" role="alert">{{ error }} <button @click="tab === 'entry' ? loadOwn() : loadReport()">重试</button></p>
    <p v-if="calendarError" class="wh-warning" role="status">{{ calendarError }}</p>
    <template v-if="tab === 'entry'">
      <p v-if="submissionBlock" class="wh-note" role="status">{{ submissionBlock }}</p>
      <div class="wh-summary"><span>本月累计 <b>{{ number(monthHours) }}</b> 小时</span><span>已填 <b>{{ new Set(monthEntries.map(x => x.date)).size }}</b> 天</span><button :disabled="!missed.length" @click="selectDay(missed[0]!)">未填工作日 <b>{{ missed.length }}</b> 天</button><button :disabled="!incomplete.length" @click="selectDay(incomplete[0]!)">填写不足 <b>{{ incomplete.length }}</b> 天</button><span>按系统设置中的应填名单检查</span><button @click="showHistory">修改记录</button>
        <div class="wh-summary-controls">
          <div class="wh-controls"><button aria-label="上一期" @click="move(-1)"><ChevronLeft :size="15" /></button><strong>{{ mode === 'calendar' ? month.slice(0, 7) : `${week[0]} 至 ${week[6]}` }}</strong><button aria-label="下一期" @click="move(1)"><ChevronRight :size="15" /></button><button @click="selectDay(today)">回到今天</button><button :disabled="loading || saving || dirty" @click="loadOwn"><RefreshCw :size="14" />刷新</button></div>
          <div class="wh-controls wh-modes"><button :class="{ active: mode === 'calendar' }" @click="changeMode('calendar')">月历</button><button :class="{ active: mode === 'week' }" @click="changeMode('week')">周表</button></div>
        </div>
      </div>
      <div v-if="mode === 'calendar'" class="wh-calendar-layout">
        <aside class="pdm-panel wh-day-editor"><header><strong>{{ selected }} · 当日工时</strong><span>合计 {{ number(total(daily)) }} 小时</span></header>
          <div v-if="dayClipboard" class="wh-controls"><span class="wh-note">{{ dayClipboard.mode === 'cut' ? '待剪切' : '已复制' }} {{ dayClipboard.date }}</span></div>
          <form @submit.prevent="saveDay"><label>日期<input type="date" :value="selected" :max="today" :disabled="saving || loading" aria-label="填报日期" @change="selectDay(($event.target as HTMLInputElement).value)"></label><fieldset :disabled="editDisabled || selected > today"><div class="wh-location-control"><span>所在地</span><div class="wh-location-options" role="radiogroup" aria-label="所在地" aria-required="true">
                <label v-for="location in locations" :key="location"><input v-model="form.location" type="radio" :name="locationGroup" :value="location" required>{{ location }}</label>
              </div></div>
              <label>项目号
                <el-tree-select v-model="form.projectId" :data="projectTree" :cache-data="projectLabelCache" :render-after-expand="false" filterable placeholder="项目号／名称" aria-label="填报项目" :disabled="editDisabled || selected > today">
                  <template #label="{ label }">
                    <template v-if="selectedProject"><strong>{{ selectedProject.code }}</strong> · {{ selectedProject.name }}</template>
                    <template v-else>{{ label }}</template>
                  </template>
                </el-tree-select>
              </label>
              <label>项目名称<input :value="projectName" readonly aria-label="自动带出项目名称" class="wh-project-name"></label><label>工时数<input v-model.number="form.hours" type="number" :min="workHourStep" :max="maxWorkHoursPerDay" :step="workHourStep" required aria-label="工时数"></label><WorkHoursPicker v-model="form.hours" /><div class="wh-controls"><button type="submit" class="pdm-primary-action">{{ editing ? '保存修改' : '保存并继续' }}</button><button type="button" class="pdm-primary-action wh-copy-previous-day" data-pdm-primary title="复制上一工作日的工时" :disabled="dirty || !calendarReady || copyingPrevious || loading" :aria-busy="copyingPrevious" @click="copyPreviousDay">复制前一天</button><button type="button" :disabled="!formDirty" @click="cancelDayEdit">取消修改</button></div></fieldset></form>
          <p v-if="selected > today" class="wh-note">未来日期仅供查看，实际工时请在当天或之后填写。</p>
          <div v-if="recent.length" class="wh-recent"><span>最近项目</span><button v-for="p in recent" :key="p.id" :disabled="editDisabled || selected > today" :title="`${p.code} · ${p.name}`" @click="form.projectId = p.id"><span>{{ p.code }} · {{ p.name }}</span></button></div>
          <h3>当日记录</h3><p v-if="!daily.length" class="wh-empty">{{ canSubmit ? '暂无记录，填写后保存即可计入汇总。' : '当日暂无记录。' }}</p><div v-for="entry in daily" :key="entry.id" class="wh-entry">
            <button type="button" class="pdm-project-code-link wh-entry-project" :aria-pressed="editing === entry.id"
              :disabled="editDisabled || dirty || selected > today" @click="resetForm(entry)">
              <b>{{ entry.projectCode }}</b> · {{ entry.projectName }}
              <small>{{ entry.location }} · {{ number(entry.hours) }} 小时</small>
            </button>
            <button type="button" :disabled="editDisabled || dirty" @click="removeDay(entry)">删除</button>
          </div>
        </aside>
        <div class="pdm-panel wh-calendar">
          <div class="wh-weekdays"><span v-for="(day,index) in ['周一','周二','周三','周四','周五','周六','周日']" :key="day" :class="{ 'wh-rest': index === 6 }">{{ day }}</span></div>
          <div class="wh-day-grid" @pointermove="moveCalendarPointer" @pointerup="finishCalendarPointer" @pointercancel="cancelCalendarPointer" @lostpointercapture="cancelCalendarPointer"><button v-for="day in days" :key="day" class="wh-day" :class="{ outside: day.slice(0,7) !== month.slice(0,7), selected: day === selected, today: day === today, missed: visibleDayStatus(day) === '未填', rest: !workingDay(day, holidays), 'is-drag-source': dragSource?.date === day, 'is-drop-target': dropTarget === day && canDropDate(day), 'is-landing': landingDay === day, 'is-cut': dayClipboard?.mode === 'cut' && dayClipboard.date === day }" :aria-label="`${day} ${number(hoursOn(entries,day))}小时`" :aria-description="filledDates.has(day) ? '已填写工时' : day > today ? '日期未到' : '尚未填写工时'" :aria-pressed="day === selected" @click="selectCalendarDay($event, day)" :data-work-hours-date="day" :data-copyable="canCopyDate(day) && !copyOpen ? '' : undefined" @pointerdown="beginCalendarPointer($event, day)" @contextmenu="showCalendarMenu($event, day)"><span class="wh-day-heading"><span class="wh-date"><span class="wh-date-number">{{ Number(day.slice(8)) }}</span> <small v-if="day === today">今天</small><small v-else-if="holidays.get(day)">{{ holidays.get(day)?.isOffDay ? holidays.get(day)?.name : '补班' }}</small></span><b v-if="hoursOn(entries,day)">{{ number(hoursOn(entries,day)) }} 小时</b></span><span v-if="(canSubmit && day <= today) || filledDates.has(day)" class="wh-day-indicator" :class="{ 'is-filled': filledDates.has(day) }" aria-hidden="true"><span class="wh-day-indicator__flip"><span class="wh-day-indicator__front"><svg viewBox="0 0 24 24"><path d="M12 5v14M5 12h14" /></svg></span><span class="wh-day-indicator__back"><svg viewBox="0 0 24 24"><path d="m5 12 4 4L19 6" /></svg></span></span></span><span v-if="hoursOn(entries,day)" class="wh-day-records"><span v-for="entry in entries.filter(x => x.date === day)" :key="entry.id" class="wh-day-record" :class="{ outside: entry.location === '厂外', 'is-added': highlightedDrop?.date === day && highlightedDrop.entries.some(item => item.projectId === entry.projectId && item.location === entry.location) }" :title="`${entry.projectCode} · ${entry.projectName} · ${entry.location} · ${number(entry.hours)}小时`"><span class="wh-day-project"><span class="wh-day-project-code">{{ entry.projectCode }}</span><span class="wh-day-project-name">{{ entry.projectName }}</span></span><span class="wh-day-record-hours">{{ number(entry.hours) }}小时</span></span></span><span v-if="visibleDayStatus(day)" class="wh-day-status" :class="{ warning: visibleDayStatus(day) === '待核对' }">{{ visibleDayStatus(day) }}</span></button></div>
          <p class="wh-note">仅已生效名单参与完整性检查，默认周日休息，节假日按日历安排。未填不代表缺勤。</p>
        </div>

      </div>
      <section v-else class="pdm-panel wh-week-panel"><div class="wh-controls wh-week-actions"><span>{{ weekDirty ? '有未保存修改' : '同一项目的厂内、厂外分行填写' }}</span><button :disabled="editDisabled" @click="rows.push(makeRow())"><Plus :size="14" />添加项目</button><button :disabled="editDisabled || weekDirty" @click="copyWeekProjects">复制上周项目</button><button :disabled="saving || loading || !weekDirty" @click="cancelChanges">取消修改</button><button class="pdm-primary-action" :disabled="editDisabled || !weekDirty" @click="saveWeek">保存本周</button></div>
        <div class="wh-table-wrap"><table class="wh-week-table"><thead><tr><th>项目号／项目名称</th><th>所在地</th><th v-for="(date,index) in week" :key="date" :class="{ 'wh-rest': !workingDay(date,holidays) }">{{ ['周一','周二','周三','周四','周五','周六','周日'][index] }}<small>{{ date.slice(5) }}</small></th><th>合计</th><th>操作</th></tr></thead><tbody><tr v-for="(row, index) in rows" :key="row.key"><td><el-tree-select v-model="row.projectId" :data="projectTree" :cache-data="projectLabelCache" :render-after-expand="false" filterable placeholder="选择项目或子项目" aria-label="周表项目" :disabled="editDisabled" /></td><td><div class="wh-location-options" role="radiogroup" :aria-label="`周表第 ${index + 1} 行所在地`">
            <label v-for="location in locations" :key="location"><input v-model="row.location" type="radio" :name="`${locationGroup}-${row.key}`" :value="location" :disabled="editDisabled">{{ location }}</label>
          </div></td><td v-for="date in week" :key="date" :class="{ 'wh-rest': !workingDay(date,holidays) }"><input v-model="row.values[date]" type="number" min="0" max="24" step="0.5" :aria-label="`${date}工时`" :disabled="editDisabled || date > today"></td><td>{{ number(Object.values(row.values).reduce<number>((n,x) => n + (Number(x) || 0),0)) }}</td><td><button :disabled="editDisabled" aria-label="移除项目行" @click="rows = rows.filter(x => x.key !== row.key)">移除</button></td></tr></tbody><tfoot><tr><th colspan="2">每日合计</th><td v-for="date in week" :key="date">{{ number(hoursOn(weekInputs,date)) }}</td><td>{{ number(total(weekInputs)) }}</td><td></td></tr></tfoot></table></div><p class="wh-note">按Tab键切换日期，0或留空表示该日没有这项工时。保存本周会更新本周所有项目记录，并保留修改历史。</p></section>
    </template>
    <template v-else-if="canViewReport && tab === 'report'">
      <section class="pdm-panel wh-report-overview" aria-label="工时汇总统计">
      <form class="wh-report-filters" @submit.prevent="loadReport"><label class="wh-date-range"><el-date-picker v-model="reportDateRange" type="daterange" value-format="YYYY-MM-DD" format="YYYY-MM-DD" aria-label="汇总日期区间" range-separator="-" start-placeholder="开始日期" end-placeholder="结束日期" unlink-panels :clearable="false" /></label><label title="仅显示参与工时的部门；选择事业部或部门时包含其下级部门"><el-tree-select :model-value="filter.department" @update:model-value="filter.department = $event || ''" :data="departmentTree" node-key="id" :props="{label: 'name', children: 'children'}" check-strictly clearable filterable :render-after-expand="false" placeholder="全部部门／事业部" aria-label="汇总部门" /></label><label><UserSelect v-model="filter.username" aria-label="汇总人员"><option value="">全部</option><option v-for="p in personnelOptions" :key="p.username" :value="p.username">{{ p.displayName }}</option></UserSelect></label><label><el-select v-model="filter.projectId" filterable clearable placeholder="全部主／子项目" aria-label="汇总项目"><el-option v-for="p in reportProjects" :key="p.id" :value="p.id" :label="`${p.code} · ${p.name}`" /></el-select></label><label><select v-model="filter.location" aria-label="汇总所在地"><option value="">全部</option><option>厂内</option><option>厂外</option></select></label><button type="submit" class="pdm-primary-action wh-report-query" :disabled="reporting">查询</button></form>
      <div v-if="report" class="wh-report-summary" aria-label="工时汇总指标">
        <article class="pdm-stat-card"><span>工时总计</span> <strong>{{ number(total(filtered.map(x => x.entry))) }} <small>小时</small></strong></article>
        <article class="pdm-stat-card"><span>厂内</span> <strong>{{ number(total(filtered.filter(x => x.entry.location === '厂内').map(x => x.entry))) }} <small>小时</small></strong></article>
        <article class="pdm-stat-card"><span>厂外</span> <strong>{{ number(total(filtered.filter(x => x.entry.location === '厂外').map(x => x.entry))) }} <small>小时</small></strong></article>
        <article class="pdm-stat-card"><span>填报人数</span> <strong>{{ new Set(filtered.map(x => x.person.username)).size }} <small>人</small></strong></article>
        <article class="pdm-stat-card"><span>整日未填</span> <strong>{{ peopleSummary.reduce((n,x) => n+x.missed.length,0) }} <small>人天</small></strong></article>
      </div>
      </section>
      <div v-if="report" class="wh-report-layout">
        <WorkHoursCompliance :view="report" :token="token" :company-id="companyId" :username="filter.username" :department="filter.department" @changed="managementChanged" />
        <div class="wh-report-analysis">
          <div class="wh-charts">
            <WorkHoursDailyChart :days="chartDays" :active="active" />
            <WorkHoursDailyChart class="wh-project-chart" title="项目投入" :days="projectChartDays" :active="active" selectable @select="showProjectChartDetails" />
          </div>
        <section class="pdm-panel wh-report-list" aria-label="工时统计列表">
          <header><div class="wh-controls wh-report-modes pdm-tabs"><button :class="{ active: reportMode === 'people' }" :aria-pressed="reportMode === 'people'" @click="reportMode = 'people'">按人员</button><button :class="{ active: reportMode === 'projects' }" :aria-pressed="reportMode === 'projects'" @click="reportMode = 'projects'">按项目</button><button :class="{ active: reportMode === 'details' }" :aria-pressed="reportMode === 'details'" @click="reportMode = 'details'">填报明细</button></div><button :disabled="reporting" @click="exportReport"><Download :size="14" />导出Excel</button></header>
      <div class="wh-table-wrap wh-report-table"><table v-if="reportMode === 'people'"><thead><tr><th>人员</th><th>部门／事业部</th><th>已填天数</th><th>工时合计</th><th>厂内</th><th>厂外</th><th>整日未填工作日</th><th>操作</th></tr></thead><tbody><tr v-for="p in peopleSummary" :key="p.person.username"><td><PersonName :name="p.person.displayName" />{{ p.person.isActive ? '' : '（已停用）' }}</td><td><DepartmentName plain :name="p.person.department" /></td><td>{{ p.days }}天</td><td>{{ number(p.hours) }}小时</td><td>{{ number(p.inside) }}</td><td>{{ number(p.outside) }}</td><td :class="{ 'wh-danger': p.missed.length }" :title="p.missed.join('、')">{{ p.missed.length }}天</td><td><button @click="showDetails(`${p.person.displayName} · 工时明细`,filtered.filter(x => x.person.username === p.person.username))">查看明细</button></td></tr></tbody></table>
      <table v-else-if="reportMode === 'projects'"><thead><tr><th>主项目号</th><th>项目名称</th><th>工时合计</th><th>厂内</th><th>厂外</th><th>人数</th><th>操作</th></tr></thead><tbody><tr v-for="p in projectSummary" :key="p.id"><td>{{ p.code }}</td><td>{{ p.name }}</td><td>{{ number(p.hours) }}小时</td><td>{{ number(p.inside) }}</td><td>{{ number(p.outside) }}</td><td>{{ p.people.size }}</td><td><button @click="showDetails(`${p.code} · ${p.name}`,filtered.filter(x => x.entry.rootProjectId === p.id))">展开项目明细</button></td></tr></tbody></table>
      <table v-else><thead><tr><th>日期</th><th>人员</th><th>所在地</th><th>工时数</th><th>项目号</th><th>项目名称</th><th>所属主项目</th></tr></thead><tbody><tr v-for="row in filtered" :key="row.entry.id"><td>{{ row.entry.date }}</td><td><PersonName :name="row.person.displayName" /></td><td>{{ row.entry.location }}</td><td>{{ number(row.entry.hours) }}</td><td>{{ row.entry.projectCode }}</td><td>{{ row.entry.projectName }}</td><td>{{ row.entry.rootProjectCode }}</td></tr></tbody></table><p v-if="!filtered.length" class="wh-empty">当前筛选范围没有填报记录</p></div><p class="wh-note">子项目工时上卷至主项目，不重复累计。整日未填按人员的全部项目记录核对，不受项目、所在地筛选影响；仅作提醒，不作为缺勤判断。</p></section></div>
      </div>
    </template>
    <Teleport to="body"><div v-if="calendarMenu" ref="calendarMenuElement" class="wh-calendar-menu el-dropdown-menu" role="menu" tabindex="-1" :aria-label="`${calendarMenu.date}工时操作`" :style="{ left: `${calendarMenu.left}px`, top: `${calendarMenu.top}px` }" @keydown="menuKeys">
      <strong>{{ calendarMenu.date }}</strong>
      <button type="button" role="menuitem" :disabled="!canCopyDate(calendarMenu.date)" @click="calendarAction('copy')">复制</button>
      <button type="button" role="menuitem" :disabled="!canCopyDate(calendarMenu.date)" @click="calendarAction('cut')">剪切</button>
      <button type="button" role="menuitem" :disabled="editDisabled || !dayClipboard || dayClipboard.context !== operationContext() || calendarMenu.date === dayClipboard.date || calendarMenu.date > today || saving || loading || dirty" @click="calendarAction('paste')">粘贴</button>
      <button type="button" role="menuitem" class="is-danger" :disabled="!canCopyDate(calendarMenu.date)" @click="calendarAction('delete')">删除</button>
    </div></Teleport>
    <el-dialog v-model="copyOpen" :title="`${copyMode === 'cut' ? '剪切' : '复制'} ${copyDate} 的记录到 ${copyTarget}`" width="660px" append-to-body :close-on-click-modal="!saving" :close-on-press-escape="!saving" :show-close="!saving">
      <p>{{ copyMode === 'cut' ? '确认后一次性移动源日期的全部工时，取消不会删除源日期记录；目标日期已有记录按项目、所在地合并。' : '核对后保存，保留目标日期原有记录；同一项目、同一所在地的工时合并累加。' }}</p>
      <div v-for="(entry,index) in copyEntries" :key="index" class="wh-copy-row"><span>{{ allProjects.find(x => x.id === entry.projectId)?.code || entry.projectId }} · {{ allProjects.find(x => x.id === entry.projectId)?.name }} · {{ entry.location }}</span><input v-model.number="entry.hours" type="number" min="0.5" max="24" step="0.5" aria-label="复制记录工时" :readonly="copyMode === 'cut'" :disabled="saving"><button v-if="copyMode === 'copy'" :disabled="saving" @click="copyEntries.splice(index,1)">移除</button></div>
      <p>保存后当日合计 {{ number(total(copiedDayEntries)) }} 小时</p><p v-if="validateHours(copiedDayEntries)" class="wh-error">{{ total(copiedDayEntries) > 24 ? '当日工时合计不能超过24小时' : validateHours(copiedDayEntries) }}</p>
      <template #footer><button :disabled="saving" @click="copyOpen = false">取消</button><button class="pdm-primary-action" :disabled="editDisabled || !copyEntries.length" @click="saveCopied">{{ copyMode === 'cut' ? '确认剪切' : '保存复制工时' }}</button></template>
    </el-dialog>
    <el-drawer v-model="detailOpen" :title="detailTitle" size="min(900px, 95vw)" append-to-body><div class="wh-table-wrap"><table><thead><tr><th>日期</th><th>人员</th><th>项目号</th><th>项目名称</th><th>所在地</th><th>工时</th></tr></thead><tbody><tr v-for="row in detailRows" :key="row.entry.id"><td>{{ row.entry.date }}</td><td><PersonName :name="row.person.displayName" /></td><td>{{ row.entry.projectCode }}</td><td>{{ row.entry.projectName }}</td><td>{{ row.entry.location }}</td><td>{{ number(row.entry.hours) }}</td></tr></tbody></table><p v-if="!detailRows.length" class="wh-empty">暂无明细</p></div></el-drawer>
    <el-drawer v-model="historyOpen" :title="`${month.slice(0,7)} · 本人工时修改记录`" size="min(760px,95vw)" append-to-body><p v-if="historyLoading">正在读取…</p><p v-else-if="!history.length">本月暂无修改记录。</p><details v-for="item in history" :key="item.id" class="wh-history"><summary>{{ new Date(item.at).toLocaleString('zh-CN',{hour12:false}) }} · <PersonName :name="displayUserName(item.actor)" /> · {{ item.dates.join('、') }}</summary><p v-if="item.reason">原因：{{ item.reason }}</p><div v-for="(list,index) in [item.before,item.after]" :key="index"><b>{{ index === 0 ? '修改前' : '修改后' }}</b><p v-if="!list.length">无记录</p><p v-for="entry in list" :key="entry.id">{{ entry.date }} · {{ entry.projectCode }} · {{ entry.projectName }} · {{ entry.location }} · {{ number(entry.hours) }}小时</p></div></details></el-drawer>
    </template>
  </section>
</template>

<style scoped>
@layer pdm-button-sizing {
  :global(:root body .wh-recent > button[data-pdm-button-size]) { justify-content: flex-start !important; }
  :global(:root body .wh-recent > button[data-pdm-button-size] > span) { text-align: left !important; }
}
.wh-day-editor .wh-location-control{display:grid;grid-template-columns:65px minmax(0,1fr);align-items:center;gap:7px}
.wh-location-options {
  --wh-location-inset: 2px;
  --pdm-control-gap: 0px;
  gap: 0;
  padding: var(--wh-location-inset);
  position: relative;
  isolation: isolate;
  display: inline-grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  inline-size: 112px;
  max-inline-size: 100%;
  min-block-size: 28px;
  box-sizing: border-box;
  border: 1px solid var(--pdm-container-border, var(--pdm-border));
  border-radius: 999px;
  background: var(--pdm-theme-accent-soft);
  color: var(--pdm-text);
}
.wh-location-options::before {
  content: '';
  position: absolute;
  inset: var(--wh-location-inset) auto var(--wh-location-inset) var(--wh-location-inset);
  z-index: -1;
  inline-size: calc(50% - var(--wh-location-inset));
  border-radius: inherit;
  background: color-mix(in srgb, var(--pdm-theme-accent) 68%, black);
  opacity: 0;
  transition: transform 320ms cubic-bezier(.47, 1.34, .41, .9), opacity 150ms ease;
}
.wh-location-options:has(input:checked)::before { opacity: 1; }
.wh-location-options:has(> label:nth-child(2) > input:checked)::before { transform: translateX(100%); }
.wh-location-options:has(input:focus-visible) {
  outline: 2px solid var(--pdm-theme-accent);
  outline-offset: 2px;
}
.work-hours .wh-location-options > label {
  position: relative;
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  place-items: center;
  gap: 0;
  border-radius: inherit;
  line-height: 1;
  white-space: nowrap;
  cursor: pointer;
  -webkit-tap-highlight-color: transparent;
}
.work-hours .wh-location-options > label:has(input:checked) {
  color: var(--pdm-on-accent);
  font-weight: 600;
}
.work-hours .wh-location-options > label:has(input:enabled:not(:checked)):hover {
  background: var(--pdm-theme-accent-soft-strong);
}
.work-hours .wh-location-options > label:has(input:disabled) { cursor: default; }
.wh-location-options:has(input:disabled):not(:has(input:enabled)) { opacity: .55; }
.work-hours .wh-location-options input[type="radio"] {
  position: absolute;
  inset: 0;
  inline-size: 100%;
  block-size: 100%;
  min-inline-size: 0;
  min-block-size: 0;
  margin: 0;
  padding: 0;
  opacity: 0;
  cursor: inherit;
}
@media (prefers-reduced-motion: reduce) {
  .wh-location-options::before { transition: none; }
}
@media (forced-colors: active) {
  .wh-location-options { border-color: ButtonText; }
  .wh-location-options::before { forced-color-adjust: none; background: Highlight; }
  .work-hours .wh-location-options > label:has(input:checked) { color: HighlightText; }
  .wh-location-options:has(input:focus-visible) { outline-color: Highlight; }
}
.work-hours .wh-week-table th:nth-child(2){width:112px}
.wh-mobile-entry{display:grid;gap:16px;width:100%;max-width:480px;margin:0 auto}
.wh-mobile-entry form{margin:0}
.wh-mobile-fields{--wh-mobile-control-height:42px;display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:16px;border:0;padding:0;margin:0;min-width:0}
.wh-mobile-fields>:is(label,.wh-location-control){display:grid;grid-template-columns:minmax(0,1fr);gap:4px;min-width:0;font-size:14px;line-height:20px}
.wh-mobile-fields .wh-location-options { inline-size: 100%; min-block-size: var(--wh-mobile-control-height); }
.work-hours .wh-mobile-fields > label > :is(input, select){display:block;box-sizing:border-box;width:100%;max-width:100%;min-width:0;height:var(--wh-mobile-control-height);min-height:var(--wh-mobile-control-height);padding:0 12px}
.wh-mobile-date-control{position:relative;display:flex;align-items:center;box-sizing:border-box;width:100%;min-width:0;height:var(--wh-mobile-control-height);padding:0 12px;border:1px solid var(--pdm-border,#cbd5e1);border-radius:999px;background:var(--pdm-surface);white-space:nowrap}
.wh-mobile-date-control:focus-within{outline:2px solid var(--pdm-primary);outline-offset:2px}
.wh-mobile-date-control input[type="date"]{position:absolute;inset:0;width:100%;height:100%!important;margin:0;opacity:0;cursor:pointer}
.wh-mobile-quick-hours{display:grid;grid-template-columns:repeat(5,minmax(0,1fr));gap:6px}
.wh-mobile-row-heading{display:flex;align-items:center;justify-content:space-between;gap:8px}
.work-hours .wh-mobile-fields :is(.wh-mobile-quick-hours,.wh-mobile-row-heading) > button{height:36px;min-height:36px;padding:0 8px;border-radius:999px;white-space:nowrap}
.wh-mobile-quick-hours > button[aria-pressed=true]{background:var(--pdm-theme-accent-soft);border-color:var(--pdm-primary);color:var(--pdm-primary)}
.wh-mobile-fields :deep(.el-select){width:100%;min-width:0}
.wh-mobile-fields :deep(.el-select__wrapper){min-height:var(--wh-mobile-control-height)}
.wh-mobile-fields :deep(input.el-select__input){min-height:0;height:24px;border:0;border-radius:0;padding:0;background:transparent;outline:0;box-shadow:none}
.wh-mobile-fields .wh-mobile-wide{grid-column:1/-1}
.work-hours .wh-mobile-fields>button{width:100%;min-height:42px;padding:8px 12px}
.work-hours{height:100%;min-height:0;overflow:auto;display:flex;flex-direction:column;gap:5px;padding:0 2px 8px;color:var(--pdm-text);font-size:12px}.work-hours button,.work-hours input,.work-hours select{font:inherit}.work-hours button:not(.wh-day),.work-hours input,.work-hours select{border:1px solid var(--pdm-border);border-radius:var(--pdm-radius-control);background:var(--pdm-surface);color:var(--pdm-text);padding:5px 8px;min-height:28px}.work-hours button{display:inline-flex;align-items:center;justify-content:center;gap:4px}.work-hours button:disabled{opacity:.55;cursor:default}.work-hours .pdm-primary-action,.work-hours button.active{background:var(--pdm-theme-accent);border-color:var(--pdm-theme-accent);color:var(--pdm-theme-on-accent,#fff)}.work-hours>.wh-tabs.pdm-tabs{align-self:stretch;flex-shrink:0;width:100%;margin-block:0!important}.wh-toolbar,.wh-title,.wh-controls,.wh-summary{display:flex;align-items:center;gap:8px;flex-wrap:wrap}.wh-toolbar{justify-content:space-between;flex-shrink:0}.wh-title>span,.wh-note,.wh-muted{color:var(--pdm-muted)}.wh-title strong{font-size:15px}.wh-summary{background:var(--pdm-surface);padding:8px 12px;gap:20px;flex-shrink:0;border-bottom:1px solid var(--pdm-border)}.wh-summary b{ color:var(--pdm-text);font-size:17px;margin:0 3px}.wh-summary>span:last-of-type{margin-left:auto;font-size:11px;color:var(--pdm-muted)}.wh-calendar-layout{display:grid;grid-template-columns:minmax(0,1fr) minmax(300px,34%);gap:8px;flex:1;min-height:520px}.wh-calendar{display:flex;flex-direction:column;overflow:hidden;min-width:0}.wh-weekdays,.wh-day-grid{display:grid;grid-template-columns:repeat(7,minmax(0,1fr))}.wh-weekdays span{text-align:center;padding:9px;background:var(--pdm-table-header)}.wh-day-grid{flex:1;grid-template-rows:repeat(6,minmax(65px,1fr))}.work-hours .wh-day{border:0;border-top:1px solid var(--pdm-border);border-right:1px solid var(--pdm-border);background:var(--pdm-surface);color:var(--pdm-text);padding:6px;display:flex;align-items:flex-start;justify-content:flex-start;flex-direction:column;gap:5px;min-width:0;text-align:left}.wh-day.rest,.wh-weekdays .wh-rest{background:color-mix(in srgb,var(--pdm-text) 9%,var(--pdm-surface))}.wh-day.outside{opacity:.45}.wh-day.selected{box-shadow:inset 0 0 0 2px var(--pdm-theme-accent);background:var(--pdm-theme-accent-soft)}.wh-day.missed{background:var(--pdm-danger-soft)}.wh-date{display:flex;align-items:center;gap:4px;flex-wrap:wrap}.wh-date small{font-size:10px; color:var(--pdm-text);overflow:hidden;max-width:70px;text-overflow:ellipsis;white-space:nowrap}.wh-day.today .wh-date{ color:var(--pdm-text);font-weight:600}.wh-day>b{ color:var(--pdm-text)}.wh-day-status{font-size:11px}.wh-day.missed .wh-day-status,.wh-danger{color:var(--pdm-danger)}.wh-day-status.warning{color:var(--pdm-orange)}.wh-note{font-size:11px;line-height:1.7;padding:4px 8px;margin:0}.wh-day-editor{overflow:auto;min-width:0;padding:0 10px 10px}.wh-day-editor>header,.wh-charts header{display:flex;justify-content:space-between;align-items:center;padding:10px 2px;border-bottom:1px solid var(--pdm-border);gap:8px}.wh-day-editor>header span{ color:var(--pdm-text)}.wh-day-editor form,.wh-day-editor fieldset{display:flex;flex-direction:column;gap:10px}.wh-day-editor form{padding:12px 0}.wh-day-editor label{display:grid;grid-template-columns:65px minmax(0,1fr);align-items:center;gap:7px}.wh-day-editor fieldset{border:0;padding:0;margin:0;min-width:0}.wh-day-editor input,.wh-day-editor select{width:100%;min-width:0}.wh-day-editor input[readonly]{background:var(--pdm-table-header);color:var(--pdm-muted)}.wh-day-editor h3{font-size:12px;border-top:1px solid var(--pdm-border);padding-top:10px}.wh-entry{display:flex;gap:5px;align-items:center;padding:8px 0;border-bottom:1px solid var(--pdm-border)}
.work-hours .wh-entry > .wh-entry-project {
  display: block;
  flex: 1;
  min-width: 0;
  padding: 4px;
  border: 0;
  background: transparent;
  text-align: left;
  text-decoration: none;
  white-space: normal;
  overflow-wrap: anywhere;
}
.work-hours .wh-entry > .wh-entry-project:disabled { opacity: 1; }
.work-hours .wh-entry > .wh-entry-project:not(:disabled):hover,
.work-hours .wh-entry > .wh-entry-project[aria-pressed="true"] { background: var(--pdm-theme-accent-soft); }
.work-hours .wh-entry > .wh-entry-project:focus-visible { outline: 2px solid var(--pdm-theme-accent); outline-offset: 1px; }
.wh-entry small { display: block; color: var(--pdm-muted); margin-top: 4px; }
.wh-entry > button:last-child { flex-shrink: 0; }
.wh-recent{display:flex;flex-wrap:wrap;gap:4px}.wh-recent>span{flex-basis:100%;color:var(--pdm-muted)}.wh-recent button{min-width:0;max-width:100%;font-size:11px!important}.wh-recent button>span{display:block;min-width:0;max-width:100%;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;text-align:left}.wh-empty{text-align:center;color:var(--pdm-muted);padding:20px 6px}.wh-error,.wh-warning{margin:0;padding:8px;background:var(--pdm-danger-soft);color:var(--pdm-danger)}.wh-warning{background:var(--pdm-surface-muted,var(--pdm-table-header));color:var(--pdm-orange)}.wh-week-panel{padding:10px}.wh-week-actions{margin-bottom:10px}.wh-week-actions>span{flex:1;color:var(--pdm-muted)}.wh-table-wrap{overflow:auto;min-width:0}.wh-table-wrap table{width:100%;border-collapse:collapse;font-size:12px;text-align:center}.wh-table-wrap th,.wh-table-wrap td{padding:8px;border-bottom:1px solid var(--pdm-border);white-space:nowrap}.wh-table-wrap th{background:var(--pdm-table-header);position:sticky;top:0}.wh-week-table{min-width:1000px;table-layout:fixed}.wh-week-table th:first-child{width:290px}.wh-week-table th:nth-child(2){width:85px}.wh-week-table th small{display:block;font-weight:400;margin-top:5px}.wh-week-table input{width:100%;min-width:60px;text-align:center}.wh-week-table .wh-rest{background:color-mix(in srgb,var(--pdm-text) 9%,var(--pdm-surface))}.wh-week-table tfoot{font-weight:600}.wh-report-filters{display:flex;gap:7px;flex-wrap:wrap;align-items:flex-end}.wh-report-filters label{display:flex;flex:0 0 120px;flex-direction:column;gap:4px;width:120px;min-width:0}.wh-report-filters .el-select,.wh-report-filters select{width:100%;box-sizing:border-box}.wh-report-filters .wh-date-range{flex-basis:280px;width:280px;max-width:100%}.wh-date-range :deep(.el-date-editor){width:100%;min-width:0;box-sizing:border-box}.wh-date-range :deep(.el-range-input){min-width:0}.wh-report-summary{justify-content:space-around;gap:12px}.wh-report-summary>span:last-of-type{margin:0;color:var(--pdm-text);font-size:12px}.wh-charts{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:5px;flex-shrink:0}.wh-charts section{min-width:0;padding:0 12px 10px}.wh-legend{font-size:11px;color:var(--pdm-muted);display:flex;align-items:center;gap:5px}.wh-legend i{width:9px;height:9px;background:var(--pdm-theme-accent)}.wh-legend i.outside{background:#f97316}.wh-bars{display:flex;gap:8px;height:190px;align-items:flex-end;overflow:auto;padding:8px 2px 0}.wh-bar-column{flex:1;min-width:35px;text-align:center;display:flex;flex-direction:column;align-items:center;justify-content:flex-end;height:100%;gap:4px;font-variant-numeric:tabular-nums}.wh-stack{width:75%;max-width:45px;display:flex;flex-direction:column;justify-content:flex-end;min-height:2px}.wh-bar-inside{background:var(--pdm-theme-accent)}.wh-bar-outside{background:#f97316}.wh-bar-column>small{font-size:10px;white-space:nowrap}.wh-report-table{flex:1;min-height:120px}.wh-report-table button{border:0!important; color:var(--pdm-text) !important;background:transparent!important}.wh-copy-row{display:flex;align-items:center;gap:6px;padding:8px;border-bottom:1px solid var(--pdm-border)}.wh-copy-row>span{flex:1}.wh-copy-row input{width:80px}.wh-history{padding:10px 0;border-bottom:1px solid var(--pdm-border)}.wh-history summary{cursor:pointer}.wh-history p{font-size:12px;overflow-wrap:anywhere}
.wh-report-overview{flex-shrink:0;min-width:0;padding:10px;display:flex;flex-direction:column;gap:8px}.wh-report-overview .wh-report-summary{margin:0;padding:8px 4px}.wh-project-empty{height:190px;box-sizing:border-box;margin:0;display:grid;place-items:center}.work-hours .wh-project-bars>.wh-bar-column{display:flex;justify-content:flex-end;min-width:90px;min-height:0;border:0;border-radius:0;background:transparent;padding:0}.wh-project-bars>.wh-bar-column:focus-visible{outline:2px solid var(--pdm-theme-accent);outline-offset:-2px}
.wh-report-layout{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:8px;align-items:start}
.wh-report-analysis{display:grid;gap:8px;min-width:0}
.wh-report-analysis .wh-charts{grid-template-columns:minmax(0,1fr)}
.wh-report-analysis .wh-report-list{min-height:320px}
.wh-report-layout :deep(.wh-compliance > .wh-check-table > table.wh-compliance-table){width:100%;min-width:0!important;table-layout:fixed}
.wh-report-layout :deep(.wh-compliance-table :is(th,td)){box-sizing:border-box;padding-inline:4px;white-space:normal;overflow-wrap:anywhere}
.wh-report-layout :deep(.wh-compliance-table .wh-person-actions){max-width:100%}
.wh-report-layout :deep(.wh-compliance-table .wh-person-actions button){min-width:0;max-width:100%;white-space:normal;overflow-wrap:anywhere}
@media(min-width:1101px){
  .wh-report-layout > :deep(.wh-compliance){grid-area:1/1;align-self:stretch;contain:size}
  .wh-report-analysis{display:contents}
  .wh-report-analysis .wh-charts{grid-area:1/2}
  .wh-report-analysis .wh-report-list{grid-area:2/2}
}
.wh-report-list{min-width:0;min-height:0;display:flex;flex-direction:column;padding:8px 12px;overflow:hidden}.wh-report-list>header{display:flex;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap;min-height:56px;margin-bottom:10px;flex-shrink:0;box-sizing:border-box}.wh-report-list .wh-report-table{min-height:0}.wh-report-list table{min-width:650px}.wh-report-list>.wh-note{flex-shrink:0}
@media(max-width:1100px){.wh-report-layout{grid-template-columns:minmax(0,1fr)}}
.wh-report-filters :deep(.el-select__wrapper),.wh-report-filters :deep(.el-date-editor),.work-hours .wh-report-filters>label>select,.work-hours .wh-report-filters>button{height:32px;min-height:32px;box-sizing:border-box}
.wh-summary{column-gap:5px}.wh-summary>span:last-of-type{margin-left:0}.wh-summary-controls{display:flex;align-items:center;gap:5px;margin-left:auto;min-width:0;flex-wrap:wrap}.wh-summary-controls>.wh-controls{flex-wrap:nowrap!important}
.wh-day-records{display:flex;flex-direction:column;gap:3px;align-self:stretch;min-height:0;overflow-y:auto;flex:1 1 0;font-size:11px}.wh-day-record{display:flex;align-items:baseline;justify-content:space-between;gap:2px 6px;flex-shrink:0;line-height:1.4;min-width:0}.wh-day-project{display:flex;gap:4px;min-width:0;flex:1}.wh-day-project-code{white-space:nowrap;flex-shrink:0}.wh-day-project-name{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;flex:1}.wh-day-record-hours{white-space:nowrap;font-variant-numeric:tabular-nums;flex-shrink:0}.wh-day .wh-date,.wh-day>b,.wh-day .wh-day-status{flex-shrink:0}
@media(max-width:1100px){.wh-day-record{flex-wrap:wrap}.wh-day-project{flex-basis:100%}.wh-day-record-hours{margin-left:auto}.wh-calendar-layout{display:flex;flex-direction:column;flex:none;min-height:0}.wh-calendar{min-height:720px}.wh-day-editor{overflow:visible;flex-shrink:0}.wh-summary{gap:10px}.wh-summary>span:last-of-type{margin-left:0}.wh-charts{grid-template-columns:minmax(0,1fr)}}
@media(max-width:760px){.wh-calendar-layout{display:flex;flex-direction:column;min-height:0}.wh-calendar{min-height:720px}.wh-day-editor{overflow:visible}.wh-day-grid{grid-template-rows:repeat(6,minmax(60px,1fr))}.wh-toolbar{gap:8px}.wh-controls{gap:4px}.wh-day{padding:4px!important;gap:4px!important;font-size:11px}.wh-day .wh-muted{display:none}.wh-charts{display:block}.wh-charts section+section{margin-top:5px}.wh-report-table table{min-width:650px}.wh-summary b{font-size:15px}.wh-weekdays span{padding:6px 2px}.wh-copy-row{flex-wrap:wrap}.wh-copy-row>span{flex-basis:100%}}
.wh-day[data-copyable]{cursor:grab;user-select:none}.wh-day.is-drag-source,.wh-day.is-cut{opacity:.6}.wh-day.is-drop-target{box-shadow:inset 0 0 0 2px var(--pdm-theme-accent);background:var(--pdm-theme-accent-soft)}.wh-day.is-cut .wh-date::after{content:'待剪切';font-size:10px;color:var(--pdm-muted)}
.wh-calendar-menu{position:fixed;z-index:3000;width:156px;box-sizing:border-box;padding:5px;border:1px solid var(--pdm-container-border);border-radius:0;background:var(--pdm-surface);color:var(--pdm-text);box-shadow:0 4px 14px #0002;font:12px var(--pdm-font-ui)}.wh-calendar-menu>strong{display:block;padding:4px 8px;border-bottom:1px solid var(--pdm-container-border)}.wh-calendar-menu>button{display:block;width:100%;min-height:30px;padding:4px 8px;border:0;background:transparent;color:inherit;font:inherit;text-align:left;cursor:pointer}.wh-calendar-menu>button:is(:hover,:focus-visible){background:var(--pdm-tabs-selected);outline:0}.wh-calendar-menu>button:disabled{opacity:.4;cursor:default}.wh-calendar-menu>button.is-danger{color:var(--pdm-danger)}
</style>

<style scoped>
@layer pdm-button-sizing {
  :root body .work-hours .wh-report-filters > .wh-report-query { background:#10b981 !important; border-color:#10b981 !important; color:#fff !important; }
  :root body .work-hours .wh-report-filters > .wh-report-query:hover:not(:disabled) { background:#059669 !important; border-color:#059669 !important; }
}

@layer pdm-button-sizing {
  :root body .work-hours .wh-day-editor .wh-controls > button.wh-copy-previous-day {
    flex: 1 0 var(--pdm-button-width, 80px) !important;
    max-width: none !important;
  }
}
</style>
