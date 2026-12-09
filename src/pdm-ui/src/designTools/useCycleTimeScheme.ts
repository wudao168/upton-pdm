import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { createClientUuid } from '../clientId'
import { ElMessage } from '../statusMessage'
import { cycleTimeHistoryLabel, saveCycleTimeScheme, type CycleTimeSchemeIdentity } from './cycleTimeHistory'
import { run, validate, type CycleTimeIssue, type CycleTimeResult, type CycleTimeWorkerResponse } from './cycleTimeEngine'
import { DRAFT_SUFFIX, MAX_SCHEME_BYTES, SCHEME_FORMAT_VERSION, newCycleTimeScheme, readScheme, schemeStorageKey } from './cycleTimeScheme'

const BACKGROUND_JOB_THRESHOLD = 350
const CALCULATION_DELAY = 110
const schemeIdPattern = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i

const errorText = (error: unknown, fallback: string) =>
  error instanceof Error && /[\u3400-\u9fff]/.test(error.message) ? error.message : fallback

export function useCycleTimeScheme(
  props: { author: string; scope: string; token: string; canSave: boolean; initialScheme?: unknown; initialRecord?: CycleTimeSchemeIdentity },
  onSaved: () => void,
) {
  const config = ref(newCycleTimeScheme(props.author))
  const result = shallowRef<CycleTimeResult | null>(null)
  const issues = shallowRef<CycleTimeIssue[]>([])
  const chartMessage = ref('正在计算…')
  const notice = ref('')
  const saving = ref(false)
  const revision = ref(0)
  const savedRecord = shallowRef<CycleTimeSchemeIdentity>()
  const canSaveRecord = computed(() => props.canSave && savedRecord.value?.canUpdate !== false)
  let worker: Worker | undefined
  let workerDisabled = false
  let timer: ReturnType<typeof setTimeout> | undefined
  let calculation = 0
  let openRequest = 0
  let saveRequest: AbortController | undefined
  let editRevision = 0
  const storageFailure = '本机草稿保存不可用。'

  try {
    if (props.initialScheme !== undefined) {
      config.value = readScheme(props.initialScheme, props.author).config
      savedRecord.value = props.initialRecord
      saveDraft()
    } else {
      const stored = localStorage.getItem(schemeStorageKey(props.scope, DRAFT_SUFFIX))
      if (stored) {
        const draft = JSON.parse(stored)
        config.value = readScheme(draft?.scheme ?? draft, props.author).config
        const record = draft?.record
        if (typeof record?.id === 'string' && schemeIdPattern.test(record.id)
          && (record.savedAt === null || (typeof record.savedAt === 'string' && Number.isFinite(Date.parse(record.savedAt))))) {
          savedRecord.value = { id: record.id, savedAt: record.savedAt, canUpdate: record.canUpdate !== false }
        }
      }
    }
  } catch {
    notice.value = '本机草稿无法读取，已打开空白方案。'
  }
  watch(() => props.author, author => { config.value.project.author = author })

  function stopCalculation() {
    calculation++
    clearTimeout(timer)
    worker?.terminate()
    worker = undefined
  }

  function calculate(prevalidated?: CycleTimeIssue[]) {
    stopCalculation()
    const task = calculation
    const [firstStep] = config.value.steps
    if (config.value.steps.length === 1 && !firstStep.name.trim()
      && firstStep.duration === '' && !firstStep.resources.length && !firstStep.preds.length
      && !firstStep.sync && firstStep.handoff === 'none' && !firstStep.target && !firstStep.buffer) {
      result.value = null
      issues.value = []
      chartMessage.value = '请填写工序名称和时长后查看节拍。'
      return
    }
    issues.value = prevalidated ?? validate(config.value)
    if (issues.value.length) {
      result.value = null
      const collision = issues.value.find(issue => issue.code === 'sync-resource')
      chartMessage.value = collision ? `同步模块冲突 · ${collision.message}` : '请修正工序设置。'
      return
    }
    const fail = (error: unknown) => {
      result.value = null
      chartMessage.value = '排程未完成。'
      issues.value = [{ message: errorText(error, '排程失败，请核对工序设置。') }]
    }
    const runOnMainThread = () => {
      try { result.value = run(config.value) }
      catch (error) { fail(error) }
    }
    if (workerDisabled || !window.Worker || config.value.steps.length * Number(config.value.quantity) <= BACKGROUND_JOB_THRESHOLD) {
      runOnMainThread()
      return
    }

    try {
      const active = new Worker(new URL('./cycleTimeWorker.ts', import.meta.url), { type: 'module' })
      worker = active
      const complete = () => {
        active.terminate()
        if (calculation !== task) return false
        worker = undefined
        return true
      }
      active.onmessage = ({ data }: MessageEvent<CycleTimeWorkerResponse>) => {
        if (!complete()) return
        if (data.data) result.value = data.data
        else fail(new Error(data.error))
      }
      active.onerror = event => {
        event.preventDefault()
        if (!complete()) return
        workerDisabled = true
        runOnMainThread()
      }
      active.postMessage(JSON.parse(JSON.stringify(config.value)))
    } catch {
      worker?.terminate()
      worker = undefined
      workerDisabled = true
      runOnMainThread()
    }
  }

  function persistDraft(snapshot?: string) {
    try {
      const scheme = snapshot ?? JSON.stringify({ version: SCHEME_FORMAT_VERSION, ...config.value })
      const draft = savedRecord.value ? `{"record":${JSON.stringify(savedRecord.value)},"scheme":${scheme}}` : scheme
      localStorage.setItem(schemeStorageKey(props.scope, DRAFT_SUFFIX), draft)
      if (notice.value === storageFailure) notice.value = ''
      return true
    } catch {
      notice.value = storageFailure
      return false
    }
  }

  function saveDraft() {
    editRevision++
    return persistDraft()
  }

  function edited() {
    saveDraft()
    stopCalculation()
    result.value = null
    chartMessage.value = '正在计算…'
    timer = setTimeout(calculate, CALCULATION_DELAY)
  }

  function copyScheme() {
    return JSON.parse(JSON.stringify({ version: SCHEME_FORMAT_VERSION, ...config.value })) as unknown
  }

  function clearScheme() {
    if (saving.value) return
    openRequest++
    savedRecord.value = undefined
    config.value = newCycleTimeScheme(props.author)
    revision.value++
    saveDraft()
    calculate()
  }

  async function saveScheme() {
    if (saving.value || !canSaveRecord.value) return
    const target = config.value.project.requiredCycleTime
    if (target != null && target !== '' && (!Number.isFinite(Number(target)) || Number(target) <= 0)) {
      ElMessage.warning('需求节拍须为大于 0 的秒数。')
      return
    }
    openRequest++
    saving.value = true
    const controller = new AbortController()
    saveRequest = controller
    const savedRevision = editRevision
    let localSaved = false
    try {
      const content = JSON.stringify({ version: SCHEME_FORMAT_VERSION, ...config.value, draft: validate(config.value).length > 0 })
      const record = savedRecord.value ?? { id: createClientUuid(), savedAt: null }
      savedRecord.value = record
      localSaved = persistDraft(content)
      const receipt = await saveCycleTimeScheme(props.token, record, content, controller.signal)
      if (controller.signal.aborted) return
      if (receipt.savedAt !== record.savedAt) {
        savedRecord.value = { ...record, savedAt: receipt.savedAt }
        persistDraft(savedRevision === editRevision ? content : undefined)
      }
      onSaved()
      ElMessage.success(savedRevision === editRevision ? `已保存到${cycleTimeHistoryLabel}。` : '已保存提交时的方案。后续编辑仍是草稿。')
    } catch (error) {
      if (!controller.signal.aborted) ElMessage.error(errorText(error, '保存节拍方案失败，请重试。') + (localSaved ? '本机草稿已保留。' : ''))
    } finally {
      saveRequest = undefined
      saving.value = false
    }
  }

  async function openScheme(files: FileList) {
    if (saving.value) {
      ElMessage.warning('请在保存完成后再打开文件。')
      return
    }
    const request = ++openRequest
    if (files.length !== 1 || !/\.json$/i.test(files[0].name)) {
      ElMessage.warning('请拖入一个 JSON 方案文件。')
      return
    }
    const file = files[0]
    try {
      if (file.size > MAX_SCHEME_BYTES) throw new Error('文件超过 16 MB。')
      const raw = JSON.parse((await file.text()).replace(/^\uFEFF/, ''))
      if (request !== openRequest) return
      const incoming = readScheme(raw, props.author)
      const errors = validate(incoming.config)
      if (errors.length && !incoming.draft) throw new Error(errors[0].message)
      config.value = incoming.config
      savedRecord.value = undefined
      revision.value++
      saveDraft()
      calculate(errors)
      ElMessage.success(`已打开方案 · ${file.name}`)
    } catch (error) {
      if (request === openRequest) ElMessage.error('无法打开文件，当前方案已保留。' + errorText(error, '请检查文件格式。'))
    }
  }

  onBeforeUnmount(() => {
    openRequest++
    saveRequest?.abort()
    stopCalculation()
  })

  const getRecordId = () => savedRecord.value?.id

  return { config, result, issues, chartMessage, notice, saving, canSaveRecord, revision, saveDraft, saveScheme, openScheme, clearScheme, copyScheme, calculate, edited, getRecordId }
}
