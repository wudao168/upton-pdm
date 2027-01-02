<script setup lang="ts">
import U9SyncTimingSettings from './U9SyncTimingSettings.vue'
import { ElMessage } from '../statusMessage'
import { userErrorMessage } from '../userErrorMessage'
import { ElMessageBox } from 'element-plus'
import { computed, onMounted, onBeforeUnmount, reactive, ref, useSlots, watch } from 'vue'
import { downloadU9MaterialDifferences, synchronizeU9MaterialCodes } from '../api'
import { getU9InventorySyncStatus, getU9MaterialFullSyncStatus, getU9MaterialIntegration, getU9ProcurementSyncStatus, requestJson, startU9InventoryFullSync, startU9MaterialFullSync, startU9ProcurementFullSync, testU9MaterialIntegration, updateU9InventorySyncSettings, updateU9MaterialFullSyncSettings, updateU9MaterialIntegration, updateU9ProcurementSyncSettings } from '../api'
import type { PurchaseSettings } from '../purchaseAnalysis'
import type {
  CrmConnectionTestResult,
  CrmCustomerSyncResult,
  CrmIntegrationSettings,
  PdmCustomer,
  U9MaterialCodeSyncRow,
  U9MaterialFullSyncStatusResponse,
  U9MaterialFullSyncSettings,
  U9MaterialIntegrationSettings,
  U9InventorySyncStatusResponse,
  U9ProcurementSyncStatusResponse,
  UpdateCrmIntegrationInput,
} from '../types'
import CustomerManagement from './CustomerManagement.vue'
import PurchaseCollectionActivity from './PurchaseCollectionActivity.vue'
import SquareLoader from './SquareLoader.vue'
import U9BomQuery from './U9BomQuery.vue'
import U9ProcurementProgress from './U9ProcurementProgress.vue'
import U9MaterialSyncScope from './U9MaterialSyncScope.vue'

const props = defineProps<{
  active?: boolean
  token: string
  companyId: string
  customers: PdmCustomer[]
  customerSettings: CrmIntegrationSettings
  pending: boolean
  canViewU9?: boolean
  canManageBase: boolean
  canManageCustomers: boolean
  onSaveCustomerSettings: (input: UpdateCrmIntegrationInput) => Promise<CrmIntegrationSettings>
  onTestCustomerConnection: () => Promise<CrmConnectionTestResult>
  onSyncCustomers: () => Promise<CrmCustomerSyncResult>
}>()

type U9Tab = 'base' | 'interfaces' | 'customers' | 'material-sync' | 'purchase-collection' | 'dingtalk'

const purchaseSettingsTitle = '采购采集设置'
const procurementSyncName = '备料同步'
const procurementSyncTitle = `U9C ${procurementSyncName}`
const procurementScope = '同步范围内项目的请购、标准采购和出入库明细'
const procurementProjectCode = ref('')
const procurementPollSeconds = ref(5)
const materialSyncPollSeconds = ref(5)
type ProcurementScopePreview = { active: number; ordinary: number; historical: number; excludedByStartProject?: number; startProjectCode?: string }
const procurementScopePreview = ref<ProcurementScopePreview>()
const writeEnabledNote = '开启后，审批通过的料品及 BOM 可自动同步至 U9C，手动同步仍需预览并确认。关闭后仅允许查询。'
const slots = useSlots()
const independentTab = () => slots['stocked-materials'] ? 'stocked-materials' : 'purchase-cost'
const activeTab = ref<U9Tab | 'stocked-materials' | 'purchase-cost'>(props.canViewU9 === false ? independentTab() : 'base')
const loading = ref(false)
const savingBase = ref(false)
const savingInterfaces = ref(false)
const testingConnection = ref(false)
const fullSyncLoading = ref(false)
const fullSyncStarting = ref(false)
const fullSyncSaving = ref(false)
const fullSyncStatus = ref<U9MaterialFullSyncStatusResponse | null>(null)
const fullSyncForm = ref<U9MaterialFullSyncSettings>()
const codeSyncOpen = ref(false)
const codeSyncInput = ref('')
const codeSyncResults = ref<U9MaterialCodeSyncRow[]>([])
const codeSyncError = ref('')
const codeSyncPending = ref(false)
const codeSyncLimit = 50
const codeSyncLabels: Record<U9MaterialCodeSyncRow['status'], string> = {
  Imported: '已导入', Reconciled: '已对账', Skipped: '待核实',
}
const codeSyncCodes = computed(() => {
  const codes = codeSyncInput.value.split(/[\n\r\t,，、;；]+/).map(code => code.trim()).filter(Boolean)
  return [...new Map(codes.map(code => [code.toUpperCase(), code])).values()]
})
const canManageFullSync = computed(() => props.canManageBase && props.canViewU9 !== false)
const fullSyncBusy = computed(() => fullSyncLoading.value || fullSyncSaving.value || fullSyncStarting.value || codeSyncPending.value)
const fullSyncSettingsKey = (settings?: U9MaterialFullSyncSettings) =>
  settings && JSON.stringify({ ...settings, categoryCodes: settings.categoryCodes?.slice().sort() })
const fullSyncFormDirty = computed(() =>
  fullSyncSettingsKey(fullSyncForm.value) !== fullSyncSettingsKey(fullSyncStatus.value?.settings))
const canSaveFullSync = computed(() => {
  const form = fullSyncForm.value
  return canManageFullSync.value && !fullSyncBusy.value && fullSyncFormDirty.value
    && Boolean(form?.scheduleTime && form.referencePageSize && form.detailBatchSize)
})
const canStartFullSync = computed(() => canManageFullSync.value && !fullSyncBusy.value
  && !fullSyncFormDirty.value && !!fullSyncStatus.value?.categories.length && fullSyncStatus.value.latestRun?.status !== 'Running')
let fullSyncContext = 0
const purchaseSettings = ref<PurchaseSettings>()
const purchaseOrganizations = ref('')
const purchaseSettingsLoading = ref(false)
const purchaseSettingsSaving = ref(false)
const purchaseSettingsError = ref('')
const inventorySyncLoading = ref(false)
const inventorySyncSaving = ref(false)
const inventorySyncStarting = ref(false)
const inventorySyncStatus = ref<U9InventorySyncStatusResponse | null>(null)
const inventorySyncForm = reactive({
  autoSyncEnabled: true,
  syncIntervalMinutes: 60,
  queryPath: '/webapi/Invtrans/QueryQohAndAvailable',
})
const syncTab = ref<'materials' | 'inventory' | 'procurement' | 'bom'>('materials')
const syncVisible = computed(() => props.active !== false && canManageFullSync.value && activeTab.value === 'material-sync')
const procurementVisible = computed(() => syncVisible.value && syncTab.value === 'procurement')
const procurementDelayed = ref(false)
const procurementSyncLoading = ref(false)
const procurementSyncSaving = ref(false)
const procurementSyncStarting = ref(false)
const procurementSyncStatus = ref<U9ProcurementSyncStatusResponse | null>(null)
const procurementRun = computed(() => procurementSyncStatus.value?.latestRun)
const procurementRunning = computed(() => procurementRun.value?.status === 'Running')
const completedProcurement = computed(() => procurementRun.value?.status === 'Succeeded' ? procurementRun.value : null)
const procurementSyncForm = reactive({
  autoSyncEnabled: true,
  syncIntervalMinutes: 15,
  queryPath: '/webapi/QueryCommon/QueryInfoBySql',
})
const integration = reactive<U9MaterialIntegrationSettings & { clientSecret: string }>({
  baseUrl: '', enterpriseCode: '', organizationCode: '', userCode: '', clientId: '', clientSecretConfigured: false,
  clientSecret: '', itemCreatePath: '/webapi/ItemMaster/Create', itemQueryPath: '/webapi/ItemMaster/Query',
  itemModifyPath: '/webapi/ItemMaster/Modify', itemDeletePath: '/webapi/ItemMaster/Delete',
  customerQueryPath: '/webapi/GetCommonReference/Create', bomCreatePath: '/webapi/BOM/Create', bomQueryPath: '/webapi/BOM/Query',
  bomModifyPath: '/webapi/BOM/Modify', bomDeletePath: '/webapi/BOM/Delete', bomBatchUnapprovePath: '/webapi/BOM/BatchUnApprove',
  bomBipQueryPagePath: '/webapi/BOM/BIPQueryPage', unitCodeMappings: {}, writeEnabled: false,
})

const customerConnectionSettings = computed<CrmIntegrationSettings>(() => ({
  ...props.customerSettings,
  baseUrl: integration.baseUrl || props.customerSettings.baseUrl,
  username: integration.userCode || props.customerSettings.username,
  passwordConfigured: props.canManageBase ? integration.clientSecretConfigured : props.customerSettings.passwordConfigured,
}))

function applyIntegrationSettings(settings: U9MaterialIntegrationSettings) {
  Object.assign(integration, settings, { clientSecret: '' })
}

async function loadIntegration() {
  if (!props.canManageBase) {
    integration.baseUrl = props.customerSettings.baseUrl
    integration.userCode = props.customerSettings.username
    integration.clientSecretConfigured = props.customerSettings.passwordConfigured
    return
  }
  loading.value = true
  try {
    applyIntegrationSettings(await getU9MaterialIntegration(props.token))
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : 'U9C基础设置加载失败')
  } finally {
    loading.value = false
  }
}

// 旧版同步任务可能只保存了数据库返回的英文异常，历史记录保持原样。
function syncFailure(message?: string | null) {
  if (!message) return ''
  if (message === 'U9C 采购明细读取不完整，未切换快照。请核对接口返回后重新刷新。')
    return 'U9C 采购明细读取不完整。请先核对本轮同步记录和服务日志。'
  if (/connect(?:ion)? timeout expired/i.test(message))
    return '连接超时，请检查 PLM 数据库和 U9C 连接后重试。'
  if (/command timeout expired/i.test(message))
    return '数据库命令执行超时，请检查数据库负载后重试。'
  return userErrorMessage(message)
}

const syncRun = computed(() => fullSyncStatus.value?.latestRun)
const progress = computed(() => syncRun.value?.progress)
const progressCategory = computed(() => {
  const code = progress.value?.categoryCode
  const name = fullSyncStatus.value?.categoryOptions?.find(c => c.code === code)?.name
  return [code, name].filter(Boolean).join(' ')
})
const progressPercent = computed(() => {
  const p = progress.value
  if (!p?.total) return null
  return Math.min(100, Math.floor(1000 * p.processed / p.total) / 10)
})
const remainingTime = computed(() => {
  const seconds = progress.value?.remainingSeconds
  if (seconds == null || seconds <= 0 || syncRun.value?.status !== 'Running') return ''
  return seconds < 60 ? `约 ${seconds} 秒` : seconds < 3600 ? `约 ${Math.ceil(seconds / 60)} 分钟`
    : `约 ${Math.floor(seconds / 3600)} 小时 ${Math.floor(seconds % 3600 / 60)} 分钟`
})
const exporting = ref(false)
let exportRequest: AbortController | undefined
async function exportDifferences() {
  const run = syncRun.value
  if (!fullSyncStatus.value?.canExportDifferences || !run?.completedAt || exporting.value) return
  const request = new AbortController()
  exportRequest = request
  exporting.value = true
  try {
    await downloadU9MaterialDifferences(run.id, props.token, request.signal)
  } catch (error) {
    if (!request.signal.aborted) ElMessage.error(error instanceof Error && /[\u4e00-\u9fa5]/.test(error.message)
      ? error.message : '导出失败，请检查连接并重新导出。')
  } finally {
    if (exportRequest === request) exporting.value = false
  }
}
onBeforeUnmount(() => exportRequest?.abort())

const progressDelayed = ref(false)
watch([syncVisible, syncTab, () => props.token, () => props.companyId],
  ([visible, tab], _, cleanup) => {
    if (!visible || tab !== 'materials') return
    let timer: number
    const request = new AbortController()
    cleanup(() => { request.abort(); window.clearTimeout(timer) })
    async function refreshProgress() {
      const status = fullSyncStatus.value
      if (request.signal.aborted) return
      try {
        if (!status || fullSyncBusy.value || document.hidden) return
        const { latestRun } = await requestJson<Pick<U9MaterialFullSyncStatusResponse, 'latestRun'>>(
          '/api/u9-material-full-sync/progress', { signal: request.signal, cache: 'no-store' }, props.token)
        if (request.signal.aborted || status !== fullSyncStatus.value || fullSyncBusy.value) return
        progressDelayed.value = false
        if (latestRun?.status === 'Running') status.latestRun = latestRun
        else if (status.latestRun?.status === 'Running' || latestRun?.id !== status.latestRun?.id) await loadFullSyncStatus()
      } catch {
        if (!request.signal.aborted) progressDelayed.value = true
      } finally {
        if (!request.signal.aborted) timer = window.setTimeout(refreshProgress, syncRun.value?.status === 'Running' ? materialSyncPollSeconds.value * 1000 : 15000)
      }
    }
    timer = window.setTimeout(refreshProgress, 1500)
  })

async function loadFullSyncStatus() {
  if (!canManageFullSync.value || fullSyncLoading.value) return
  const context = fullSyncContext
  fullSyncLoading.value = true
  try {
    const status = await getU9MaterialFullSyncStatus(props.token)
    if (context !== fullSyncContext) return
    if (!fullSyncFormDirty.value) fullSyncForm.value = status.settings ? { ...status.settings } : undefined
    progressDelayed.value = false
    fullSyncStatus.value = status
  } catch (error) {
    if (context !== fullSyncContext) return
    ElMessage.error(error instanceof Error ? error.message : 'U9C料品自动同步状态加载失败')
  } finally {
    if (context === fullSyncContext) fullSyncLoading.value = false
  }
}

async function saveFullSyncSettings() {
  if (!canSaveFullSync.value || !fullSyncForm.value) return
  const context = fullSyncContext
  fullSyncSaving.value = true
  try {
    const saved = await updateU9MaterialFullSyncSettings(fullSyncForm.value, props.token)
    if (context !== fullSyncContext) return
    fullSyncForm.value = { ...saved }
    if (fullSyncStatus.value) fullSyncStatus.value.settings = saved
    ElMessage.success('料品对账设置已保存')
    await loadFullSyncStatus()
  } catch (error) {
    if (context !== fullSyncContext) return
    ElMessage.error(error instanceof Error ? error.message : '料品对账设置保存失败')
  } finally {
    if (context === fullSyncContext) fullSyncSaving.value = false
  }
}

watch([() => props.companyId, () => props.token, canManageFullSync], () => {
  ++fullSyncContext
  exportRequest?.abort()
  exporting.value = progressDelayed.value = false
  fullSyncStatus.value = null
  fullSyncForm.value = undefined
  fullSyncLoading.value = fullSyncSaving.value = fullSyncStarting.value = false
  codeSyncPending.value = codeSyncOpen.value = false
  codeSyncInput.value = codeSyncError.value = ''
  codeSyncResults.value = []
  void loadFullSyncStatus()
})

function openCodeSync() {
  codeSyncInput.value = codeSyncError.value = ''
  codeSyncResults.value = []
  codeSyncOpen.value = true
}

async function runCodeSync() {
  if (!canManageFullSync.value || codeSyncPending.value || !codeSyncCodes.value.length || codeSyncCodes.value.length > codeSyncLimit) return
  const context = fullSyncContext
  codeSyncPending.value = true
  codeSyncResults.value = []
  codeSyncError.value = ''
  try {
    const rows = await synchronizeU9MaterialCodes(codeSyncCodes.value, props.token)
    if (context !== fullSyncContext) return
    codeSyncResults.value = rows
    await loadFullSyncStatus()
  } catch (error) {
    if (context === fullSyncContext) codeSyncError.value = error instanceof Error ? error.message : '按料号同步失败，请稍后重试。'
  } finally {
    if (context === fullSyncContext) codeSyncPending.value = false
  }
}

watch([activeTab, () => props.companyId], async ([tab, company], [, previousCompany], onCleanup) => {
  if (tab !== 'purchase-collection' || !props.canManageBase) return
  let current = true
  onCleanup(() => { current = false })
  if (company !== previousCompany) purchaseSettings.value = undefined
  purchaseSettingsLoading.value = true
  purchaseSettingsError.value = ''
  try {
    const settings = await requestJson<PurchaseSettings>('/api/purchase-analysis/settings', {}, props.token)
    if (!current) return
    purchaseSettings.value = settings
    purchaseOrganizations.value = settings.organizations.join('、')
  } catch (error) {
    if (current) purchaseSettingsError.value = error instanceof Error ? error.message : `${purchaseSettingsTitle}加载失败。`
  } finally {
    if (current) purchaseSettingsLoading.value = false
  }
})

async function savePurchaseSettings() {
  if (!props.canManageBase || !purchaseSettings.value || purchaseSettingsSaving.value) return
  const company = props.companyId
  purchaseSettingsSaving.value = true
  purchaseSettingsError.value = ''
  try {
    const input = { ...purchaseSettings.value, organizations: purchaseOrganizations.value.split(/[,，、\s]+/).filter(Boolean) }
    const saved = await requestJson<PurchaseSettings>('/api/purchase-analysis/settings', { method: 'PUT', body: JSON.stringify(input) }, props.token)
    if (company === props.companyId) {
      purchaseSettings.value = saved
      purchaseOrganizations.value = saved.organizations.join('、')
    }
    ElMessage.success(`${purchaseSettingsTitle}已保存`)
  } catch (error) {
    if (company === props.companyId) purchaseSettingsError.value = error instanceof Error ? error.message : `${purchaseSettingsTitle}保存失败。`
  } finally {
    purchaseSettingsSaving.value = false
  }
}

async function runFullSyncNow() {
  if (!canStartFullSync.value) return
  const context = fullSyncContext
  try {
    await ElMessageBox.confirm(
      '立即按已保存的同步范围读取 U9C 并对账？PLM 已有的研发资料及启停状态会保留，差异单独记录。新料品导入初始资料后由 PLM 主控。本操作不修改 U9C。',
      '确认全量同步',
      { confirmButtonText: '开始同步', cancelButtonText: '取消' },
    )
  } catch { return }
  if (context !== fullSyncContext || !canStartFullSync.value) return
  fullSyncStarting.value = true
  try {
    const result = await startU9MaterialFullSync(props.token)
    if (context !== fullSyncContext) return
    ElMessage.success(result.message)
    await loadFullSyncStatus()
  } catch (error) {
    if (context !== fullSyncContext) return
    ElMessage.error(error instanceof Error ? error.message : 'U9C料品全量同步启动失败')
  } finally {
    if (context === fullSyncContext) fullSyncStarting.value = false
  }
}

async function loadInventorySyncStatus() {
  if (!props.canManageBase) return
  inventorySyncLoading.value = true
  try {
    inventorySyncStatus.value = await getU9InventorySyncStatus(props.token)
    Object.assign(inventorySyncForm, inventorySyncStatus.value.settings)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : 'U9C库存同步状态加载失败')
  } finally {
    inventorySyncLoading.value = false
  }
}

async function saveInventorySyncSettings() {
  if (!props.canManageBase || inventorySyncSaving.value) return
  inventorySyncSaving.value = true
  try {
    const saved = await updateU9InventorySyncSettings(inventorySyncForm, props.token)
    Object.assign(inventorySyncForm, saved)
    if (inventorySyncStatus.value) inventorySyncStatus.value.settings = saved
    ElMessage.success('库存自动同步设置已保存')
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '库存自动同步设置保存失败')
  } finally {
    inventorySyncSaving.value = false
  }
}

async function runInventorySyncNow() {
  if (!props.canManageBase || inventorySyncStarting.value) return
  try {
    await ElMessageBox.confirm(
      '立即从U9C只读获取当前组织的完整库存，并在全部成功后切换PLM库存快照？该操作不会修改U9C。',
      '确认库存全量刷新',
      { confirmButtonText: '刷新', cancelButtonText: '取消' },
    )
  } catch { return }
  inventorySyncStarting.value = true
  try {
    const result = await startU9InventoryFullSync(props.token)
    ElMessage.success(result.message)
    window.setTimeout(() => void loadInventorySyncStatus(), 800)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : 'U9C库存全量刷新启动失败')
  } finally {
    inventorySyncStarting.value = false
  }
}

let procurementContext = 0
let procurementStartTimer: number | undefined
function resetProcurementContext() {
  procurementContext++
  procurementDelayed.value = false
  window.clearTimeout(procurementStartTimer)
  procurementSyncStatus.value = null
  procurementSyncLoading.value = procurementSyncSaving.value = procurementSyncStarting.value = false
}
onBeforeUnmount(resetProcurementContext)

async function loadProcurementSyncStatus() {
  if (!props.canManageBase || procurementSyncLoading.value) return
  const context = procurementContext
  procurementSyncLoading.value = true
  try {
    const status = await getU9ProcurementSyncStatus(props.token)
    if (context !== procurementContext) return
    const old = procurementSyncStatus.value?.settings
    // 刷新运行状态时保留尚未保存的间隔、开关和接口路径。
    if (!old || (old.autoSyncEnabled === procurementSyncForm.autoSyncEnabled &&
        old.syncIntervalMinutes === procurementSyncForm.syncIntervalMinutes && old.queryPath === procurementSyncForm.queryPath)) {
      Object.assign(procurementSyncForm, status.settings)
    }
    procurementSyncStatus.value = status
    procurementDelayed.value = false
  } catch {
    if (context === procurementContext) {
      procurementDelayed.value = true
      ElMessage.error(`${procurementSyncName}状态加载失败，请刷新状态重试。`)
    }
  } finally {
    if (context === procurementContext) procurementSyncLoading.value = false
  }
}
watch([() => props.companyId, () => props.token, () => props.canManageBase], () => {
  resetProcurementContext()
  void loadProcurementSyncStatus()
})

// 只读当前页的运行状态。空闲时也检查定时启动，切换页签或账号后丢弃旧响应。
watch([procurementVisible, () => props.companyId, () => props.token],
  ([visible], _, cleanup) => {
    if (!visible) return
    let disposed = false
    let checking = false
    let timer: number
    const poll = async () => {
      if (document.hidden || disposed || checking) return
      window.clearTimeout(timer)
      checking = true
      const previous = procurementSyncStatus.value
      try {
        if (procurementSyncLoading.value) return
        if (!previous) return await loadProcurementSyncStatus()
        const { latestRun, lastSuccessAt, recentRuns, nextActiveAt, nextOrdinaryAt } = await getU9ProcurementSyncStatus(props.token)
        if (!disposed && previous === procurementSyncStatus.value && !procurementSyncLoading.value) {
          Object.assign(previous, { latestRun, lastSuccessAt, recentRuns, nextActiveAt, nextOrdinaryAt })
          procurementDelayed.value = false
        }
      } catch {
        if (!disposed && previous === procurementSyncStatus.value) procurementDelayed.value = true
      } finally {
        checking = false
        if (!disposed && !document.hidden) timer = window.setTimeout(poll, procurementRunning.value ? procurementPollSeconds.value * 1000 : 30000)
      }
    }
    document.addEventListener('visibilitychange', poll)
    void poll()
    cleanup(() => {
      disposed = true
      window.clearTimeout(timer)
      document.removeEventListener('visibilitychange', poll)
    })
  })

async function saveProcurementSyncSettings() {
  if (!props.canManageBase || !procurementSyncStatus.value || procurementSyncSaving.value) return
  const context = procurementContext
  procurementSyncSaving.value = true
  try {
    const saved = await updateU9ProcurementSyncSettings(procurementSyncForm, props.token)
    if (context !== procurementContext) return
    Object.assign(procurementSyncForm, saved)
    if (procurementSyncStatus.value) procurementSyncStatus.value.settings = saved
    ElMessage.success(`${procurementSyncName}设置已保存`)
  } catch (error) {
    if (context === procurementContext) ElMessage.error(userErrorMessage(error instanceof Error ? error.message : `${procurementSyncName}设置保存失败`))
  } finally {
    if (context === procurementContext) procurementSyncSaving.value = false
  }
}

async function runProcurementSyncNow(mode = '') {
  if (!props.canManageBase || procurementSyncStarting.value || procurementRunning.value) return
  const context = procurementContext
  const resumeId = mode === 'resume' ? procurementRun.value?.id : undefined
  const code = mode === 'project' ? procurementProjectCode.value.trim() : ''
  if (mode === 'project' && !code) return
  const scope = mode === 'full' ? '全部启用项目的完整历史' : code ? `${code} 所属主子项目的完整历史` : procurementScope
  try {
    await ElMessageBox.confirm(
      resumeId ? '继续上一轮备料同步？系统将复用有效断点。断点过期、范围或快照基线变化时，可能重新读取全部明细。全部核对通过后才会更新快照。' : `启动后台同步并从 U9C 读取${scope}？同步成功后更新相关快照。`,
      procurementSyncTitle,
      { confirmButtonText: resumeId ? '继续同步' : '立即同步', cancelButtonText: '取消' },
    )
  } catch { return }
  if (context !== procurementContext || procurementRunning.value || procurementSyncStarting.value) return
  procurementSyncStarting.value = true
  try {
    await startU9ProcurementFullSync(props.token, mode, code, resumeId)
    if (context !== procurementContext) return
    ElMessage.success(`${procurementSyncTitle}已在后台启动。`)
    window.clearTimeout(procurementStartTimer)
    procurementStartTimer = window.setTimeout(() => void loadProcurementSyncStatus(), 1200)
  } catch (error) {
    if (context === procurementContext) ElMessage.error(userErrorMessage(error instanceof Error ? error.message : `${procurementSyncName}启动失败`))
  } finally {
    if (context === procurementContext) procurementSyncStarting.value = false
  }
}

async function previewProcurementScope() {
  const context = procurementContext
  try {
    const preview = await requestJson<ProcurementScopePreview>('/api/u9-procurement-sync/scope', {}, props.token)
    if (context === procurementContext) procurementScopePreview.value = preview
  } catch (error) {
    if (context === procurementContext) ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '读取同步范围失败。'))
  }
}

function buildUpdateInput(clientSecret: string | null) {
  return {
    baseUrl: integration.baseUrl.trim(),
    enterpriseCode: integration.enterpriseCode.trim(),
    organizationCode: integration.organizationCode.trim(),
    userCode: integration.userCode.trim(),
    clientId: integration.clientId.trim(),
    clientSecret,
    itemCreatePath: integration.itemCreatePath.trim(),
    itemQueryPath: integration.itemQueryPath.trim(),
    itemModifyPath: integration.itemModifyPath.trim(),
    itemDeletePath: integration.itemDeletePath.trim(),
    customerQueryPath: integration.customerQueryPath.trim(),
    bomCreatePath: integration.bomCreatePath.trim(),
    bomQueryPath: integration.bomQueryPath.trim(),
    bomModifyPath: integration.bomModifyPath.trim(),
    bomDeletePath: integration.bomDeletePath.trim(),
    bomBatchUnapprovePath: integration.bomBatchUnapprovePath.trim(),
    bomBipQueryPagePath: integration.bomBipQueryPagePath.trim(),
    unitCodeMappings: {},
    writeEnabled: integration.writeEnabled,
  }
}

async function saveBaseSettings() {
  if (![integration.baseUrl, integration.enterpriseCode, integration.organizationCode, integration.userCode, integration.clientId].every(value => value.trim())) {
    ElMessage.warning('U9C地址、企业编码、组织编码、用户编码和应用ID不能为空')
    return
  }
  if (!integration.clientSecretConfigured && !integration.clientSecret.trim()) {
    ElMessage.warning('首次配置必须填写应用密钥')
    return
  }
  savingBase.value = true
  try {
    const saved = await updateU9MaterialIntegration(buildUpdateInput(integration.clientSecret.trim() || null), props.token)
    applyIntegrationSettings(saved)
    ElMessage.success('U9C基础设置已加密保存')
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : 'U9C基础设置保存失败')
  } finally {
    savingBase.value = false
  }
}

async function testConnection() {
  testingConnection.value = true
  try {
    const result = await testU9MaterialIntegration(props.token)
    ElMessage.success(`U9C认证成功：企业 ${result.enterpriseCode} / 组织 ${result.organizationCode}`)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : 'U9C认证测试失败')
  } finally {
    testingConnection.value = false
  }
}

async function saveInterfaceSettings() {
  if (!inventorySyncStatus.value || !procurementSyncStatus.value) {
    ElMessage.warning(`库存或${procurementSyncName}接口设置尚未加载完成，请刷新后重试`)
    return
  }
  const inventoryQueryPath = inventorySyncForm.queryPath.trim()
  const procurementQueryPath = procurementSyncForm.queryPath.trim()
  if (!inventoryQueryPath.startsWith('/')) {
    ElMessage.warning('库存查询接口路径必须以/开头')
    return
  }
  if (!procurementQueryPath.startsWith('/webapi/')) {
    ElMessage.warning(`${procurementSyncName}查询接口路径必须以/webapi/开头`)
    return
  }
  if (integration.writeEnabled) {
    try {
      await ElMessageBox.confirm(
        writeEnabledNote,
        '确认开启 U9C 真实写入',
        { type: 'warning', confirmButtonText: '确认开启', cancelButtonText: '保持关闭' },
      )
    } catch (error) {
      if (error === 'cancel' || error === 'close') return
      throw error
    }
  }
  savingInterfaces.value = true
  try {
    const [saved, savedInventorySettings, savedProcurementSettings] = await Promise.all([
      updateU9MaterialIntegration(buildUpdateInput(null), props.token),
      updateU9InventorySyncSettings({
        autoSyncEnabled: inventorySyncForm.autoSyncEnabled,
        syncIntervalMinutes: inventorySyncForm.syncIntervalMinutes,
        queryPath: inventoryQueryPath,
      }, props.token),
      updateU9ProcurementSyncSettings({
        autoSyncEnabled: procurementSyncForm.autoSyncEnabled,
        syncIntervalMinutes: procurementSyncForm.syncIntervalMinutes,
        queryPath: procurementQueryPath,
      }, props.token),
    ])
    applyIntegrationSettings(saved)
    Object.assign(inventorySyncForm, savedInventorySettings)
    inventorySyncStatus.value.settings = savedInventorySettings
    Object.assign(procurementSyncForm, savedProcurementSettings)
    procurementSyncStatus.value.settings = savedProcurementSettings
    ElMessage.success(`U9C接口设置已保存，真实写入已${saved.writeEnabled ? '开启' : '关闭'}`)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : 'U9C接口设置保存失败')
  } finally {
    savingInterfaces.value = false
  }
}

const fullSyncStatusText = computed(() => {
  switch (fullSyncStatus.value?.latestRun?.status) {
    case 'Running': return '同步中'
    case 'Succeeded': return syncRun.value?.skippedCount ? '完成，有跳过' : '已完成'
    case 'PartiallySucceeded': return '部分完成'
    case 'Interrupted': return '已中断'
    case 'Failed': return '失败'
    default: return '尚未运行'
  }
})

const fullSyncTagType = computed(() => {
  switch (fullSyncStatus.value?.latestRun?.status) {
    case 'Running': return 'primary'
    case 'Succeeded': return syncRun.value?.skippedCount ? 'warning' : 'success'
    case 'PartiallySucceeded': return 'warning'
    case 'Interrupted': return 'warning'
    case 'Failed': return 'danger'
    default: return 'info'
  }
})

const fullSyncInactivatedCount = computed(() =>
  (fullSyncStatus.value?.latestRun?.categoryResults ?? []).reduce((total, item) => total + (item.inactivatedCount ?? 0), 0))
const fullSyncConflictCount = computed(() =>
  (fullSyncStatus.value?.latestRun?.categoryResults ?? []).reduce((total, item) => total + (item.conflictCount ?? 0), 0))
const fullSyncProcessedCount = computed(() => {
  const run = fullSyncStatus.value?.latestRun
  return run ? (run.createdCount + run.refreshedCount).toLocaleString('zh-CN') : '—'
})
const fullSyncPlan = computed(() => {
  const settings = fullSyncStatus.value?.settings
  if (!settings) return '—'
  if (!settings.autoSyncEnabled) return '自动对账已关闭'
  if (settings.categoryCodes?.length === 0) return '未选择同步分类'
  return '按同步时间策略'
})
const inventorySyncStatusText = computed(() => {
  const status = inventorySyncStatus.value?.latestRun?.status
  if (status === 'Running') return '刷新中'
  if (status === 'Succeeded') return '最近刷新成功'
  if (status === 'Failed') return '最近刷新失败'
  if (status === 'Interrupted') return '最近刷新已中断'
  return '尚未刷新'
})
const inventorySyncTagType = computed(() => inventorySyncStatus.value?.latestRun?.status === 'Succeeded' ? 'success'
  : inventorySyncStatus.value?.latestRun?.status === 'Failed' ? 'danger'
    : ['Running', 'Interrupted'].includes(inventorySyncStatus.value?.latestRun?.status ?? '') ? 'warning' : 'info')
const procurementSyncStatusText = computed(() => {
  const run = procurementRun.value
  if (!run) return '尚未同步'
  if (run.status === 'Running') return '同步中'
  // 跳页后还可能发生其他错误。任务结果和未补齐的批次数分别展示。
  if (run.status === 'Failed') return '同步失败'
  if (run.status === 'Interrupted') return '同步已中断'
  if (run.status !== 'Succeeded') return '状态待确认'
  const seconds = run.progress ? Math.round(run.progress.elapsedMs / 1000)
    : run.completedAt ? Math.round((Date.parse(run.completedAt) - Date.parse(run.startedAt)) / 1000) : 0
  if (!(seconds > 0)) return '同步成功'
  return '同步成功 · ' + (seconds >= 60 ? Math.floor(seconds / 60) + ' 分 ' : '') + seconds % 60 + ' 秒'
})
const procurementSyncTagType = computed(() => procurementSyncStatus.value?.latestRun?.status === 'Succeeded' ? 'success'
  : procurementSyncStatus.value?.latestRun?.status === 'Failed' ? 'danger'
    : ['Running', 'Interrupted'].includes(procurementSyncStatus.value?.latestRun?.status ?? '') ? 'warning' : 'info')

function formatSyncTime(value?: string | null, timeZone?: string) {
  return value ? new Date(value).toLocaleString('zh-CN', { hour12: false, timeZone }) : '—'
}

onMounted(() => {
  void loadIntegration()
  void loadFullSyncStatus()
  void loadInventorySyncStatus()
  void loadProcurementSyncStatus()
})
</script>

<template>
  <section class="pdm-project-manager u9-integration-page pdm-loading-host" aria-label="系统接口">
    <SquareLoader v-if="loading" overlay label="正在加载U9C接口设置" />
    <el-tabs v-model="activeTab" class="u9-interface-tabs">
      <el-tab-pane v-if="canViewU9 !== false" label="基础设置" name="base">
        <section class="pdm-panel u9-settings-card" aria-label="U9C基础设置">
          <header class="u9-card-heading">
            <div><h2>基础设置</h2><p>所有U9C接口共用服务地址和OAuth2参数；应用密钥只加密保存，页面不会回显。</p></div>
            <span :class="integration.clientSecretConfigured ? 'pdm-status is-ok' : 'pdm-status is-warn'">{{ integration.clientSecretConfigured ? 'OAuth已配置' : 'OAuth未配置' }}</span>
          </header>
          <el-alert v-if="!canManageBase" title="当前账号没有U9C基础设置维护权限，仅可查看客户同步所使用的地址和用户。" type="info" :closable="false" show-icon />
          <el-form label-position="top" class="u9-settings-form">
            <div class="u9-form-grid">
              <el-form-item label="U9C地址" required><el-input v-model="integration.baseUrl" name="u9BaseUrl" :disabled="!canManageBase" placeholder="http://服务器/U9" /></el-form-item>
              <el-form-item label="应用ID" required><el-input v-model="integration.clientId" name="u9ClientId" :disabled="!canManageBase" /></el-form-item>
              <el-form-item label="企业编码" required><el-input v-model="integration.enterpriseCode" name="u9EnterpriseCode" :disabled="!canManageBase" /></el-form-item>
              <el-form-item label="组织编码" required><el-input v-model="integration.organizationCode" name="u9OrganizationCode" :disabled="!canManageBase" /></el-form-item>
              <el-form-item label="用户编码" required><el-input v-model="integration.userCode" name="u9UserCode" :disabled="!canManageBase" /></el-form-item>
              <el-form-item :label="integration.clientSecretConfigured ? '应用密钥（已配置，留空不修改）' : '应用密钥'" required>
                <el-input v-model="integration.clientSecret" name="u9ClientSecret" type="password" show-password autocomplete="new-password" :disabled="!canManageBase" />
              </el-form-item>
            </div>
            <div v-if="canManageBase" class="u9-actions">
              <el-button type="primary" :loading="savingBase" @click="saveBaseSettings">保存基础设置</el-button>
              <el-button :loading="testingConnection" :disabled="!integration.clientSecretConfigured" @click="testConnection">测试已保存连接</el-button>
            </div>
          </el-form>
        </section>
      </el-tab-pane>

      <el-tab-pane v-if="canManageBase" label="接口设置" name="interfaces">
        <section class="pdm-panel u9-settings-card" aria-label="U9C接口设置">
          <el-form label-position="top">
            <section class="u9-interface-group" aria-label="客户接口">
              <h3>客户接口</h3>
              <div class="u9-form-grid">
                <el-form-item label="客户查询接口路径"><el-input v-model="integration.customerQueryPath" name="u9CustomerQueryPath" /></el-form-item>
              </div>
            </section>
            <section class="u9-interface-group" aria-label="料品接口">
              <h3>料品接口</h3>
              <div class="u9-form-grid">
                <el-form-item label="料品创建接口路径"><el-input v-model="integration.itemCreatePath" name="u9ItemCreatePath" /></el-form-item>
                <el-form-item label="料品查询接口路径"><el-input v-model="integration.itemQueryPath" name="u9ItemQueryPath" /></el-form-item>
                <el-form-item label="料品修改接口路径"><el-input v-model="integration.itemModifyPath" name="u9ItemModifyPath" /></el-form-item>
                <el-form-item label="料品删除接口路径"><el-input v-model="integration.itemDeletePath" name="u9ItemDeletePath" /></el-form-item>
              </div>
            </section>
            <section class="u9-interface-group" aria-label="库存接口">
              <h3>库存与采购接口</h3>
              <div class="u9-form-grid">
                <el-form-item label="库存查询接口路径"><el-input v-model.trim="inventorySyncForm.queryPath" name="u9InventoryQueryPath" /></el-form-item>
                <el-form-item :label="`${procurementSyncName}查询接口路径`"><el-input v-model.trim="procurementSyncForm.queryPath" name="u9ProcurementQueryPath" /></el-form-item>
              </div>
            </section>
            <section class="u9-interface-group" aria-label="BOM接口">
              <h3>BOM接口</h3>
              <div class="u9-form-grid">
                <el-form-item label="BOM创建接口路径"><el-input v-model="integration.bomCreatePath" name="u9BomCreatePath" /></el-form-item>
                <el-form-item label="BOM查询接口路径"><el-input v-model="integration.bomQueryPath" name="u9BomQueryPath" /></el-form-item>
                <el-form-item label="BOM修改接口路径"><el-input v-model="integration.bomModifyPath" name="u9BomModifyPath" /></el-form-item>
                <el-form-item label="BOM删除接口路径"><el-input v-model="integration.bomDeletePath" name="u9BomDeletePath" /></el-form-item>
                <el-form-item label="BOM弃审接口路径"><el-input v-model="integration.bomBatchUnapprovePath" name="u9BomBatchUnapprovePath" /></el-form-item>
                <el-form-item label="BOM记录定位接口路径"><el-input v-model="integration.bomBipQueryPagePath" name="u9BomBipQueryPagePath" /></el-form-item>
              </div>
            </section>
            <el-checkbox v-model="integration.writeEnabled">启用 U9C 真实写入</el-checkbox>
            <p class="u9-write-note">{{ writeEnabledNote }}</p>
            <div class="u9-actions"><el-button type="primary" :loading="savingInterfaces" @click="saveInterfaceSettings">保存接口设置</el-button></div>
          </el-form>
        </section>
      </el-tab-pane>

      <el-tab-pane v-if="canManageCustomers" label="客户查询" name="customers">
        <CustomerManagement
          :customers="customers"
          :integration-settings="customerConnectionSettings"
          :customer-query-path="integration.customerQueryPath"
          :pending="pending"
          :on-save-settings="onSaveCustomerSettings"
          :on-test-connection="onTestCustomerConnection"
          :on-sync-customers="onSyncCustomers"
        />
      </el-tab-pane>

      <el-tab-pane v-if="canManageFullSync" label="料品同步" name="material-sync" class="sync-pane">
        <el-tabs v-model="syncTab" class="sync-tabs" aria-label="同步分类">
          <el-tab-pane name="materials" label="料品对账">
        <U9SyncTimingSettings v-if="syncTab === 'materials'" :token="token" job="materials" @saved="materialSyncPollSeconds = $event.progressSeconds" />
        <section class="pdm-panel u9-settings-card pdm-loading-host" aria-label="U9C料品自动全量同步">
          <SquareLoader v-if="fullSyncLoading" overlay label="正在加载自动同步状态" />
          <header class="u9-card-heading">
            <div><h2>U9C料品自动对账</h2><p>首次及手动执行全量对账，定时优先核对新增和变更。<template v-if="fullSyncStatus?.fullIntervalHours">距上次全量满 {{ fullSyncStatus.fullIntervalHours }} 小时后，下次定时执行全量。</template></p></div>
            <div class="u9-actions">
              <el-tag :type="fullSyncTagType">{{ fullSyncStatusText }}</el-tag>
              <el-button type="primary" :loading="fullSyncStarting" :disabled="!canStartFullSync" @click="runFullSyncNow">立即全量同步</el-button>
              <el-button :disabled="fullSyncBusy || fullSyncStatus?.latestRun?.status === 'Running'" @click="openCodeSync">按料号同步</el-button>
              <el-button v-if="fullSyncStatus?.canExportDifferences" :loading="exporting"
                :disabled="fullSyncBusy || !syncRun?.completedAt || !progress || fullSyncFormDirty" @click="exportDifferences">导出差异</el-button>
              <el-button :loading="fullSyncLoading" :disabled="fullSyncBusy" @click="loadFullSyncStatus">刷新</el-button>
            </div>
          </header>
          <section v-if="progress && syncRun" class="sync-live" aria-label="料品对账进度" aria-live="polite">
            <div class="sync-live-line">
              <strong>{{ progress.isFull ? '全量' : '增量' }}{{ progress.resuming ? '续传' : '对账' }}</strong>
              <b v-if="progressCategory">{{ progressCategory }}</b>
              <span>{{ progress.stage }}</span>
              <span>{{ progress.processed.toLocaleString('zh-CN') }}<template v-if="progress.total != null"> / {{ progress.total.toLocaleString('zh-CN') }}</template> 条</span>
              <b v-if="progressPercent != null">{{ progressPercent }}%</b>
              <span v-if="remainingTime">本分类明细剩余{{ remainingTime }}</span>
            </div>
            <progress v-if="progressPercent != null" max="100" :value="progressPercent" aria-label="当前阶段进度" />
            <div class="sync-live-line pdm-muted">
              <span>已复用 {{ progress.reused.toLocaleString('zh-CN') }} 条</span>
              <span>更新于 {{ formatSyncTime(progress.updatedAt) }}</span>
              <span>最近完整全量 {{ formatSyncTime(progress.lastFullAt) }}</span>
              <span v-if="syncRun.status === 'Running'">连续 {{ fullSyncStatus?.idleMinutes }} 分钟无进展才中断</span>
            </div>
          </section>
          <p v-if="progressDelayed" class="u9-scope-warning">暂时无法更新进度，正在重试。请以最近更新时间为准。</p>
          <el-alert title="U9C 未返回、停用或字段不一致时只记录对账差异，不覆盖 PLM、不自动改变启停。库存、采购和财务数据继续由 U9C 主控。历史 U9C 来源物料经同号核对后由 PLM 接管。" type="info" :closable="false" show-icon />
          <el-dialog v-if="codeSyncOpen" v-model="codeSyncOpen" title="按料号同步" width="min(620px, 96vw)" class="pdm-fit-dialog"
            align-center append-to-body :close-on-click-modal="false" :close-on-press-escape="!codeSyncPending" :show-close="!codeSyncPending">
            <el-form label-position="top" :disabled="codeSyncPending" @submit.prevent="runCodeSync">
              <el-form-item label="U9C 料号">
                <el-input v-model="codeSyncInput" type="textarea" :rows="4" maxlength="10000" aria-label="U9C 料号"
                  placeholder="每行一个料号，也可用逗号分隔" @input="codeSyncResults = []; codeSyncError = ''" />
              </el-form-item>
              <div class="pdm-toolbar">
                <span aria-live="polite">已输入 {{ codeSyncCodes.length }} / {{ codeSyncLimit }} 个料号</span>
                <el-button native-type="submit" type="primary" data-pdm-primary :loading="codeSyncPending"
                  :disabled="!codeSyncCodes.length || codeSyncCodes.length > codeSyncLimit">开始同步</el-button>
              </div>
              <el-alert v-if="codeSyncError" :title="codeSyncError" type="error" :closable="false" />
            </el-form>
            <el-table v-if="codeSyncResults.length" :data="codeSyncResults" aria-label="按料号同步结果" max-height="320">
              <el-table-column prop="materialCode" label="料号" min-width="135" />
              <el-table-column prop="categoryCode" label="U9C 分类" min-width="85" />
              <el-table-column label="结果" min-width="78"><template #default="{ row }">{{ codeSyncLabels[row.status as U9MaterialCodeSyncRow['status']] }}</template></el-table-column>
              <el-table-column prop="message" label="说明" min-width="145" />
            </el-table>
          </el-dialog>
          <el-form v-if="fullSyncForm" label-position="top" class="u9-settings-form" :disabled="fullSyncBusy" @submit.prevent="saveFullSyncSettings">
            <div class="u9-form-grid u9-full-sync-form">
              <el-form-item label="自动对账"><el-switch v-model="fullSyncForm.autoSyncEnabled" aria-label="自动对账" /></el-form-item>
              <el-form-item label="料号每页上限"><el-input-number v-model="fullSyncForm.referencePageSize" aria-label="料号每页上限" :min="100" :max="1000" :precision="0" /></el-form-item>
              <el-form-item label="明细每批上限"><el-input-number v-model="fullSyncForm.detailBatchSize" aria-label="明细每批上限" :min="1" :max="50" :precision="0" /></el-form-item>
            </div>
            <U9MaterialSyncScope v-if="fullSyncStatus?.categoryOptions && fullSyncForm.categoryCodes"
              v-model="fullSyncForm.categoryCodes" :options="fullSyncStatus.categoryOptions" :disabled="fullSyncBusy">
              <template #time="{ value }">{{ formatSyncTime(value, 'Asia/Shanghai') }}</template>
            </U9MaterialSyncScope>
            <div class="u9-actions">
              <el-button type="primary" native-type="submit" :loading="fullSyncSaving" :disabled="!canSaveFullSync">保存对账设置</el-button>
              <span v-if="fullSyncForm.categoryCodes?.length === 0" class="u9-scope-warning">{{ fullSyncFormDirty ? '保存后不再同步任何分类，已有料品保留。' : '请勾选分类并保存后再同步。' }}</span>
              <span v-else-if="fullSyncFormDirty" class="u9-scope-warning">设置尚未保存，请先保存再启动同步。</span>
              <span v-else class="pdm-muted">同步范围与批量设置在下一轮生效。</span>
            </div>
          </el-form>
          <dl class="full-sync-summary">
            <div><dt>执行计划</dt><dd>{{ fullSyncPlan }}</dd></div>
            <div><dt>下次预计执行（北京时间）</dt><dd>{{ fullSyncStatus?.latestRun?.status === 'Running' ? '本轮执行中' : formatSyncTime(fullSyncStatus?.nextRunAt, 'Asia/Shanghai') }}</dd></div>
            <div><dt>最近开始</dt><dd>{{ formatSyncTime(fullSyncStatus?.latestRun?.startedAt) }}</dd></div>
            <div><dt>最近完成</dt><dd>{{ formatSyncTime(fullSyncStatus?.latestRun?.completedAt) }}</dd></div>
            <div><dt>最近成功</dt><dd>{{ formatSyncTime(fullSyncStatus?.lastSuccessAt) }}</dd></div>
            <div><dt>分类进度</dt><dd>{{ fullSyncStatus?.latestRun?.completedCategoryCount ?? 0 }} / {{ fullSyncStatus?.latestRun?.categoryCount ?? fullSyncStatus?.categories.length ?? 0 }}</dd></div>
            <div><dt>本轮对账（新建＋刷新）</dt><dd>{{ fullSyncProcessedCount }}</dd></div>
            <div><dt>PLM处理</dt><dd>新建 {{ fullSyncStatus?.latestRun?.createdCount ?? 0 }} · 刷新 {{ fullSyncStatus?.latestRun?.refreshedCount ?? 0 }} · 停用 {{ fullSyncInactivatedCount }} · 冲突 {{ fullSyncConflictCount }} · 跳过 {{ fullSyncStatus?.latestRun?.skippedCount ?? 0 }}</dd></div>
          </dl>
          <div v-if="fullSyncStatus && !fullSyncStatus.categoryOptions" class="full-sync-categories" aria-label="自动同步分类">
            <strong>当前同步范围</strong>
            <el-tag v-for="category in fullSyncStatus?.categories ?? []" :key="category.code" effect="plain">{{ category.code }} {{ category.name }}</el-tag>
            <span v-if="!fullSyncStatus.categories.length" class="pdm-muted">未选择同步分类</span>
          </div>
          <el-alert v-if="fullSyncStatus?.latestRun?.lastError" :title="syncFailure(fullSyncStatus.latestRun.lastError)" type="error" :closable="false" show-icon />
          <el-table :data="fullSyncStatus?.latestRun?.categoryResults ?? []" row-key="categoryCode" class="full-sync-table" empty-text="尚无分类同步结果">
            <el-table-column prop="categoryCode" label="分类" width="90" />
            <el-table-column prop="categoryName" label="分类名称" min-width="150" />
            <el-table-column prop="maximumSequence" label="最大流水" width="110" />
            <el-table-column prop="discoveredCount" label="参照发现" width="80" />
            <el-table-column prop="createdCount" label="新建" width="80" />
            <el-table-column prop="refreshedCount" label="刷新" width="80" />
            <el-table-column prop="reusedCount" label="复用" width="80" />
            <el-table-column label="每页／每批上限" width="112"><template #default="{ row }">{{ row.referencePageSize == null ? '—' : `${row.referencePageSize} / ${row.detailBatchSize}` }}</template></el-table-column>
            <el-table-column prop="inactivatedCount" label="停用" width="80" />
            <el-table-column prop="conflictCount" label="冲突" width="80" />
            <el-table-column prop="skippedCount" label="跳过" width="80" />
            <el-table-column label="状态" width="100"><template #default="{ row }"><el-tag :type="row.succeeded ? row.skippedCount ? 'warning' : 'success' : 'danger'">{{ row.succeeded ? row.skippedCount ? '有跳过' : '完成' : '失败' }}</el-tag></template></el-table-column>
            <el-table-column prop="error" label="说明" min-width="220" show-overflow-tooltip><template #default="{ row }">{{ syncFailure(row.error) }}</template></el-table-column>
          </el-table>
        </section>
          </el-tab-pane>
          <el-tab-pane name="inventory" label="库存同步">
        <section class="pdm-panel u9-settings-card pdm-loading-host" aria-label="U9C库存自动全量刷新">
          <SquareLoader v-if="inventorySyncLoading" overlay label="正在加载库存同步状态" />
          <header class="u9-card-heading">
            <div><h2>U9C库存自动全量刷新</h2><p>按设置周期只读刷新“料品库存”快照；只有整批成功才切换新快照，失败时继续使用上一次完整数据。</p></div>
            <div class="u9-actions"><el-tag :type="inventorySyncTagType">{{ inventorySyncStatusText }}</el-tag><el-button type="primary" :loading="inventorySyncStarting" :disabled="inventorySyncStatus?.latestRun?.status === 'Running'" @click="runInventorySyncNow">立即同步</el-button><el-button :loading="inventorySyncLoading" @click="loadInventorySyncStatus">刷新状态</el-button></div>
          </header>
          <el-form label-position="top" class="u9-settings-form">
            <div class="u9-form-grid">
              <el-form-item label="自动同步"><el-switch v-model="inventorySyncForm.autoSyncEnabled" active-text="启用" inactive-text="关闭" /></el-form-item>
            </div>
            <div class="u9-actions"><el-button type="primary" :loading="inventorySyncSaving" @click="saveInventorySyncSettings">保存库存同步设置</el-button></div>
          </el-form>
          <dl class="full-sync-summary inventory-sync-summary">
            <div><dt>执行计划</dt><dd>{{ inventorySyncForm.autoSyncEnabled ? '按同步时间策略' : '已关闭' }}</dd></div>
            <div><dt>最近开始</dt><dd>{{ formatSyncTime(inventorySyncStatus?.latestRun?.startedAt) }}</dd></div>
            <div><dt>最近完成</dt><dd>{{ formatSyncTime(inventorySyncStatus?.latestRun?.completedAt) }}</dd></div>
            <div><dt>最近成功</dt><dd>{{ formatSyncTime(inventorySyncStatus?.lastSuccessAt) }}</dd></div>
            <div><dt>U9C源明细</dt><dd>{{ inventorySyncStatus?.latestRun?.sourceRowCount ?? 0 }}</dd></div>
            <div><dt>库存快照明细</dt><dd>{{ inventorySyncStatus?.latestRun?.storedRowCount ?? 0 }}</dd></div>
            <div><dt>覆盖料号</dt><dd>{{ inventorySyncStatus?.latestRun?.materialCount ?? 0 }}</dd></div>
            <div><dt>下次预计同步</dt><dd>{{ formatSyncTime(inventorySyncStatus?.nextRunAt) }}</dd></div>
          </dl>
          <el-alert v-if="inventorySyncStatus?.latestRun?.lastError" :title="syncFailure(inventorySyncStatus.latestRun.lastError)" type="error" :closable="false" show-icon />
          <U9SyncTimingSettings v-if="syncTab === 'inventory'" :token="token" job="inventory" />
        </section>
          </el-tab-pane>
          <el-tab-pane name="procurement" :label="procurementSyncName">
        <section class="pdm-panel u9-settings-card pdm-loading-host" :aria-label="procurementSyncTitle">
          <SquareLoader v-if="procurementSyncLoading" overlay :label="`正在读取${procurementSyncName}状态`" />
          <header class="u9-card-heading">
            <div><h2>{{ procurementSyncTitle }}</h2><p>从 U9C 只读获取{{ procurementScope }}，用于备料、项目预算和风险统计。包含历史单据，不按 BOM 物料逐条查询。采购分析和库存另行同步。</p></div>
            <div class="u9-actions"><el-tag :type="procurementSyncTagType">{{ procurementSyncStatusText }}</el-tag><el-button type="primary" data-pdm-primary :loading="procurementSyncStarting" :disabled="procurementRunning" @click="runProcurementSyncNow(procurementRun?.canResume ? 'resume' : '')">{{ procurementRunning ? '正在同步' : procurementRun?.canResume ? '继续同步' : '立即同步' }}</el-button><el-button :loading="procurementSyncLoading" @click="loadProcurementSyncStatus">刷新状态</el-button></div>
          </header>
          <div class="u9-actions">
            <el-input v-model="procurementProjectCode" aria-label="指定同步的项目号" placeholder="项目号" style="width: 140px" />
            <el-button :disabled="procurementRunning || procurementSyncStarting || !procurementProjectCode.trim()" @click="runProcurementSyncNow('project')">指定项目同步</el-button>
            <el-button :disabled="procurementRunning || procurementSyncStarting" @click="runProcurementSyncNow('full')">全量核对</el-button>
            <el-button @click="previewProcurementScope">查看范围</el-button>
            <small v-if="procurementScopePreview">
              活跃 {{ procurementScopePreview.active }} · 普通 {{ procurementScopePreview.ordinary }} · 超期 {{ procurementScopePreview.historical }}
              <template v-if="procurementScopePreview.startProjectCode">
                · 起始 {{ procurementScopePreview.startProjectCode }} · 另排除 {{ procurementScopePreview.excludedByStartProject ?? 0 }}
              </template>
            </small>
          </div>
          <el-alert v-if="procurementRun?.lastError" :title="syncFailure(procurementRun.lastError)" type="error" :closable="false" show-icon>
            <template v-if="procurementSyncStatus?.lastSuccessAt">最近成功 {{ formatSyncTime(procurementSyncStatus.lastSuccessAt) }}。</template>
            「刷新状态」只查看进度，不会启动同步。
          </el-alert>
          <U9ProcurementProgress :run="procurementRun" :active="procurementVisible" :delayed="procurementDelayed"
            :automatic="procurementSyncStatus?.settings.autoSyncEnabled" />
          <el-form label-position="top" class="u9-settings-form">
            <div class="u9-form-grid">
              <el-form-item label="自动同步"><el-switch v-model="procurementSyncForm.autoSyncEnabled" active-text="启用" inactive-text="关闭" /></el-form-item>
            </div>
            <div class="u9-actions"><el-button type="primary" :disabled="!procurementSyncStatus" :loading="procurementSyncSaving" @click="saveProcurementSyncSettings">保存设置</el-button></div>
          </el-form>
          <dl class="full-sync-summary inventory-sync-summary">
            <div><dt>执行计划</dt><dd>{{ !procurementSyncStatus ? '—' : procurementSyncStatus.settings.autoSyncEnabled ? '按项目和单据分级' : '已关闭' }}</dd></div>
            <div><dt>活跃项目预计执行</dt><dd>{{ formatSyncTime(procurementSyncStatus?.nextActiveAt) }}</dd></div>
            <div><dt>普通项目预计执行</dt><dd>{{ formatSyncTime(procurementSyncStatus?.nextOrdinaryAt) }}</dd></div>
            <div><dt>最近开始</dt><dd>{{ formatSyncTime(procurementSyncStatus?.latestRun?.startedAt) }}</dd></div>
            <div><dt>最近结束</dt><dd>{{ formatSyncTime(procurementSyncStatus?.latestRun?.completedAt) }}</dd></div>
            <div><dt>最近成功</dt><dd>{{ formatSyncTime(procurementSyncStatus?.lastSuccessAt) }}</dd></div>
            <div><dt>U9C源明细</dt><dd>{{ completedProcurement?.sourceRowCount ?? '—' }}</dd></div>
            <div><dt>快照明细</dt><dd>{{ completedProcurement?.storedRowCount ?? '—' }}</dd></div>
            <div><dt>项目范围</dt><dd>{{ completedProcurement?.projectCount ?? procurementRun?.progress?.projectCount ?? '—' }}</dd></div>
          </dl>
          <U9SyncTimingSettings v-if="procurementVisible" :token="token" job="procurement" @saved="procurementPollSeconds = $event.progressSeconds; procurementScopePreview = undefined" />
        </section>
          </el-tab-pane>
          <el-tab-pane name="bom" label="BOM查询与维护">
            <U9BomQuery :token="token" :organization-code="integration.organizationCode" :write-enabled="integration.writeEnabled" />
          </el-tab-pane>
        </el-tabs>
      </el-tab-pane>
      <el-tab-pane v-if="canManageBase" label="采购采集" name="purchase-collection" lazy>
        <section class="pdm-panel u9-settings-card pdm-loading-host" :aria-label="purchaseSettingsTitle">
          <SquareLoader v-if="purchaseSettingsLoading" overlay :label="`正在加载${purchaseSettingsTitle}`" />
          <header class="u9-card-heading">
            <div><h2>{{ purchaseSettingsTitle }}</h2><p>配置当前公司的U9C组织与历史范围。所选组织全部采集成功后更新采购快照。</p></div>
          </header>
          <el-alert v-if="purchaseSettingsError" :title="purchaseSettingsError" type="error" :closable="false" show-icon />
          <el-form v-if="purchaseSettings && !purchaseSettingsLoading" label-position="top" class="u9-settings-form" :disabled="purchaseSettingsSaving" @submit.prevent="savePurchaseSettings">
            <div class="u9-form-grid">
              <el-form-item label="U9C组织编码（多个用顿号或逗号分隔）"><el-input v-model="purchaseOrganizations" aria-label="采集组织编码" /></el-form-item>
              <el-form-item label="历史范围（月）"><el-input-number v-model="purchaseSettings.historyMonths" aria-label="历史范围（月）" :min="1" :max="120" :precision="0" /></el-form-item>
              <el-form-item label="自动同步"><el-switch v-model="purchaseSettings.autoSync" aria-label="自动同步" /></el-form-item>
            </div>
            <el-button type="primary" native-type="submit" :loading="purchaseSettingsSaving" :disabled="!purchaseOrganizations.trim() || !purchaseSettings.historyMonths || !purchaseSettings.intervalMinutes">保存采集设置</el-button>
          </el-form>
          <U9SyncTimingSettings v-if="activeTab === 'purchase-collection'" :token="token" :company-id="companyId" job="purchase-analysis" />
          <PurchaseCollectionActivity v-if="active !== false && activeTab === 'purchase-collection'" :key="companyId"
            :token="token" :configured="!!purchaseSettings?.organizations.length" :settings-busy="purchaseSettingsLoading || purchaseSettingsSaving" />
        </section>
      </el-tab-pane>

      <el-tab-pane v-if="canManageBase && $slots.dingtalk" label="钉钉应用" name="dingtalk" lazy>
        <slot name="dingtalk" />
      </el-tab-pane>
      <el-tab-pane v-if="$slots['stocked-materials']" label="常备件设置" name="stocked-materials" lazy>
        <slot name="stocked-materials" />
      </el-tab-pane>
      <el-tab-pane v-if="$slots['purchase-cost']" label="未税成本同步" name="purchase-cost" lazy>
        <slot name="purchase-cost" :visible="activeTab === 'purchase-cost'" />
      </el-tab-pane>
    </el-tabs>
  </section>
</template>

<style scoped>
.u9-integration-page{min-width:0;min-height:0}.u9-interface-tabs{min-height:0;flex:1 1 auto;display:flex;flex-direction:column;overflow:hidden;margin-top:4px}.u9-interface-tabs :deep(.el-tabs__content){min-height:0;flex:1 1 auto;overflow:hidden}.u9-interface-tabs :deep(.el-tab-pane){min-height:0;height:100%;overflow:auto}.u9-settings-card{padding:24px}.u9-card-heading{display:flex;align-items:flex-start;justify-content:space-between;gap:18px;margin-bottom:20px}.u9-card-heading h2{margin:0 0 6px;font-size:var(--pdm-font-size-heading)}.u9-card-heading p{margin:0;color:var(--pdm-muted);line-height:1.4}.u9-settings-form{margin-top:18px}.u9-form-grid{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:0 18px}.u9-interface-group{margin:0 0 16px;padding:16px 18px 4px;border:1px solid var(--pdm-border-soft);border-radius:8px;background:var(--pdm-table-header)}.u9-interface-group h3{margin:0 0 14px;font-size:var(--pdm-font-size-heading);color:var(--pdm-text)}.u9-actions{display:flex;align-items:center;gap:10px;margin-top:4px}.sync-live{display:grid;gap:6px;padding:8px 0;font-size:var(--pdm-font-size-body)}
.sync-live-line{display:flex;flex-wrap:wrap;gap:4px 14px;align-items:center}
.sync-live progress{width:100%;height:10px;accent-color:var(--el-color-primary)}
.full-sync-summary{display:grid;grid-template-columns:repeat(6,minmax(0,1fr));gap:12px;margin:20px 0}.full-sync-summary div{padding:14px 16px;border:1px solid var(--pdm-border-soft);border-radius:8px;background:var(--pdm-table-header)}.full-sync-summary dt{margin-bottom:6px;color:var(--pdm-muted);font-size:12px}.full-sync-summary dd{margin:0;color:var(--pdm-text);font-weight:600}.full-sync-categories{display:flex;align-items:center;flex-wrap:wrap;gap:8px;margin:0 0 16px}.full-sync-categories strong{margin-right:4px}.full-sync-table{width:100%}.u9-write-note{margin:6px 0 18px;color:var(--pdm-orange);font-size:12px}@media(max-width:900px){.u9-form-grid,.sync-live{display:grid;gap:6px;padding:8px 0;font-size:var(--pdm-font-size-body)}
.sync-live-line{display:flex;flex-wrap:wrap;gap:4px 14px;align-items:center}
.sync-live progress{width:100%;height:10px;accent-color:var(--el-color-primary)}
.full-sync-summary{grid-template-columns:1fr}.u9-settings-card{padding:18px}}
.u9-full-sync-form{grid-template-columns:repeat(auto-fit,minmax(170px,1fr))}
.sync-live{display:grid;gap:6px;padding:8px 0;font-size:var(--pdm-font-size-body)}
.sync-live-line{display:flex;flex-wrap:wrap;gap:4px 14px;align-items:center}
.sync-live progress{width:100%;height:10px;accent-color:var(--el-color-primary)}
.full-sync-summary{grid-template-columns:repeat(auto-fit,minmax(150px,1fr))}
.u9-actions{flex-wrap:wrap}
.u9-card-heading{flex-wrap:wrap}
.u9-scope-warning{color:var(--pdm-orange)}
.sync-pane .sync-tabs { display:flex; flex-direction:column; height:100%; min-height:0 }
.sync-tabs :deep(.el-tabs__header) { flex:none; margin-bottom:6px }
.sync-tabs .u9-actions { gap:6px }
.sync-tabs .u9-actions :deep(.el-button + .el-button) { margin-left:0 }
@media(max-width:720px) {
  .sync-tabs .u9-settings-card { padding:12px }
  .sync-tabs .u9-card-heading { gap:8px; margin-bottom:12px }
  .sync-tabs .u9-form-grid { grid-template-columns:repeat(auto-fit,minmax(145px,1fr)) }
  .sync-tabs .full-sync-summary { gap:6px; grid-template-columns:repeat(auto-fit,minmax(140px,1fr)) }
  .sync-tabs .full-sync-summary div { padding:10px }
}
</style>
