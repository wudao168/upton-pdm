<script setup lang="ts">
import { actionColumnTooltip } from '../tableActionTooltip'
import { readPlmStorage } from '../plmStorage'
import PersonName from './PersonName.vue'
import ColumnSettingsList from './ColumnSettingsList.vue'
import { orderColumns, useColumnSettings } from '../columnSettings'
import { useUserDisplayName as usePersonDisplayName } from '../userDisplay'
const displayUserName = usePersonDisplayName()
import SearchField from './SearchField.vue'
import MoreActions from './MoreActions.vue'
import { useProjectCenterAccess } from '../projectCenterAccess'
const { export: projectExport, write: projectWritable, procurementReturnEdit } = useProjectCenterAccess()
import ProcurementReturnDialog from './ProcurementReturnDialog.vue'
import { ElMessage } from '../statusMessage'
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { getProjectExportMetadata, getManufacturingVersion, getProjectProcurementTracking, listBom, listMaterialInventory, readLiveProcurementList } from '../api'
import type { BomItem, ProjectProcurementTrackingItem, ProjectProcurementTrackingResult, U9InventoryRow } from '../types'
import { inventoryScopes, isDefaultInventoryWarehouse, sumProcurementInventory } from '../procurementInventory'
import SquareLoader from './SquareLoader.vue'
import BomFilesDialog from './BomFilesDialog.vue'
import { downloadProcurementWorkbook } from '../procurementWorkbook'
import { isManufacturing, manufacturingValue, isManufacturingReady } from '../procurementManufacturing'
import { deliveryDay, isProcurementRiskMetric, matchesProcurementMetric, purchaseBalanceValue, summarizeProcurementTracking, type ProcurementMetric } from '../procurementMetrics'
import { productionMovementLabels, productionMovementNote } from '../productionTracking'
import { readTablePreference, tablePreferenceVersion, writeTablePreference } from '../plmTablePreferences'
import { materialStockPlan } from '../materialStockPlans'

const props = defineProps<{ projectId: string; token: string; username: string }>()

type ColumnKey = keyof Pick<ProjectProcurementTrackingItem,
  'sequence' | 'projectCode' | 'subprojectCode' | 'materialCode' | 'materialName' | 'impactStage' | 'specification' | 'remark' | 'brand' |
  'quantity' | 'purchaseGap' | 'purchaseRequisitionNumbers' | 'purchaseRequisitionStatus' | 'purchaseRequisitionCreatedAt' | 'purchaseRequisitionDeliveryDate' |
  'purchaseOrderNumbers' | 'purchaseOrderStatus' | 'buyerName' | 'purchaseQuantity' | 'arrivedQuantity' | 'purchaseRemark' |
  'purchaseDeliveryDate' | 'latestDeliveryDate' | 'bomKind' | 'releasePackageNumber' | 'requestedQuantity' | 'approvedQuantity' |
  'assemblyStartDate' | 'commissioningStartDate'> | 'inventoryQuantity' | MovementColumn | 'dataSource' | 'revision' | 'supplier' | 'productionReceivedAt' | 'files'

type MovementColumn = 'receiptDate' | 'receiptQuantity' | 'issueDate' | 'issueQuantity'
const movementColumns: MovementColumn[] = ['receiptDate', 'receiptQuantity', 'issueDate', 'issueQuantity']
const isMovementColumn = (key: ColumnKey): key is MovementColumn => movementColumns.includes(key as MovementColumn)

interface ColumnDefinition { key: ColumnKey; label: string; width: number; fixedWidth?: number; defaultVisible: boolean; align?: 'left' | 'center' | 'right' }

const columnDefinitions: ColumnDefinition[] = [
  { key: 'sequence', label: '序号', width: 64, fixedWidth: 40, defaultVisible: true, align: 'center' },
  { key: 'projectCode', label: '项目号', width: 118, fixedWidth: 70, defaultVisible: false },
  { key: 'subprojectCode', label: '子项目号', width: 126, fixedWidth: 70, defaultVisible: false },
  { key: 'materialCode', label: '物料编码', width: 142, fixedWidth: 85, defaultVisible: true },
  { key: 'materialName', label: '物料名称', width: 240, fixedWidth: 120, defaultVisible: true },
  { key: 'impactStage', label: '关键', width: 90, fixedWidth: 60, defaultVisible: true, align: 'center' },
  { key: 'specification', label: '型号', width: 260, defaultVisible: true },
  { key: 'remark', label: '备注', width: 150, defaultVisible: true },
  { key: 'brand', label: '品牌', width: 110, defaultVisible: true },
  { key: 'files', label: '图纸附件', width: 100, fixedWidth: 90, defaultVisible: false, align: 'center' },
  { key: 'quantity', label: '数量', width: 88, fixedWidth: 40, defaultVisible: true, align: 'right' },
  { key: 'inventoryQuantity', label: '库存', width: 100, fixedWidth: 40, defaultVisible: true, align: 'right' },
  { key: 'purchaseGap', label: '补购缺口', width: 110, fixedWidth: 84, defaultVisible: true, align: 'center' },
  { key: 'assemblyStartDate', label: '装配日期', width: 132, fixedWidth: 70, defaultVisible: true },
  { key: 'commissioningStartDate', label: '调试日期', width: 132, fixedWidth: 70, defaultVisible: true },
  { key: 'purchaseRequisitionNumbers', label: 'PR', width: 170, defaultVisible: false },
  { key: 'purchaseRequisitionStatus', label: '请购状态', width: 132, fixedWidth: 60, defaultVisible: true },
  { key: 'purchaseRequisitionCreatedAt', label: '请购日期', width: 132, fixedWidth: 70, defaultVisible: true },
  { key: 'purchaseRequisitionDeliveryDate', label: '需求日期', width: 100, fixedWidth: 70, defaultVisible: true },
  { key: 'purchaseOrderNumbers', label: 'PO', width: 170, defaultVisible: true },
  { key: 'purchaseOrderStatus', label: '采购状态', width: 124, fixedWidth: 60, defaultVisible: true },
  { key: 'buyerName', label: '采购员', width: 124, fixedWidth: 50, defaultVisible: true },
  { key: 'purchaseQuantity', label: '购买数', width: 100, fixedWidth: 40, defaultVisible: true, align: 'right' },
  { key: 'arrivedQuantity', label: '到货数', width: 100, fixedWidth: 40, defaultVisible: true, align: 'right' },
  { key: 'purchaseRemark', label: '采购备注', width: 180, defaultVisible: true },
  { key: 'purchaseDeliveryDate', label: '预计交期', width: 100, fixedWidth: 70, defaultVisible: true },
  { key: 'latestDeliveryDate', label: '最新交期', width: 100, fixedWidth: 70, defaultVisible: true },
  { key: 'receiptDate', label: '入库日期', width: 100, fixedWidth: 70, defaultVisible: true },
  { key: 'receiptQuantity', label: '入库数', width: 100, fixedWidth: 40, defaultVisible: true, align: 'right' },
  { key: 'issueDate', label: '出库日期', width: 100, fixedWidth: 70, defaultVisible: true },
  { key: 'issueQuantity', label: '出库数', width: 100, fixedWidth: 40, defaultVisible: true, align: 'right' },
  { key: 'bomKind', label: 'BOM类别', width: 96, defaultVisible: false },
  { key: 'releasePackageNumber', label: '发布包号', width: 170, defaultVisible: false },
  { key: 'requestedQuantity', label: '请购数量', width: 100, fixedWidth: 40, defaultVisible: false, align: 'right' },
  { key: 'approvedQuantity', label: '已批准数量', width: 112, fixedWidth: 40, defaultVisible: false, align: 'right' },
  { key: 'dataSource', label: '数据来源', width: 110, defaultVisible: true },
  { key: 'revision', label: '版次', width: 80, defaultVisible: true },
  { key: 'supplier', label: '外协供应商', width: 150, defaultVisible: true },
  { key: 'productionReceivedAt', label: '生产接收日期', width: 132, defaultVisible: true },
]

const manufacturingColumnHints: Partial<Record<ColumnKey, string>> = {
  inventoryQuantity: '检验合格且尚未领用的数量。',
  purchaseRequisitionNumbers: '发布包号。',
  purchaseRequisitionStatus: '生产接收状态。',
  purchaseRequisitionCreatedAt: '发布日期。',
  purchaseOrderNumbers: '制造批次。',
  purchaseOrderStatus: '制造进度。',
  buyerName: '制造负责人。',
  purchaseQuantity: '已分配数量。',
  arrivedQuantity: '已交检数量，尚不代表检验合格。',
  purchaseRemark: '制造备注。',
  purchaseDeliveryDate: '预计完成或交货日期。',
  receiptDate: '最近一次检验合格日期。',
  receiptQuantity: '累计检验合格数量。',
  issueDate: '最近一次实际领用日期。',
  issueQuantity: '累计实际领用数量。',
  requestedQuantity: '需求数量。',
  approvedQuantity: '已发布数量。',
}
function columnHint(key: ColumnKey) {
  if (key === 'purchaseGap') return gapHint
  const hint = manufacturingColumnHints[key]
  if (!hasManufacturing.value || !hint) return undefined
  return `${manufacturingOnly.value ? '非标件' : '制造件'}显示${hint}`
}

const loading = ref(false)
const exporting = ref(false)
const result = ref<ProjectProcurementTrackingResult | null>(null)
const selectedFiles = ref<ProjectProcurementTrackingItem | null>(null)
const returnRow = ref<ProjectProcurementTrackingItem | null>(null)
const gapHint = '每种物料仅显示一次补购缺口，优先显示在未采购的需求行。库存不自动抵扣。点击查看采购退货明细。'
function purchaseSummary(row: ProjectProcurementTrackingItem) {
  return procurementStats.value.followUp.get(row)?.purchaseSummary
}
function openReturnReview(row: ProjectProcurementTrackingItem) {
  returnRow.value = purchaseSummary(row) ?? null
}
function returnSaved() {
  ElMessage.success('退货核实已保存')
  void load()
}
const inventory = ref<Record<string, { rows?: U9InventoryRow[]; hint: string }>>({})
const selectedInventoryWarehouses = ref<string[] | null>(null)
const draftInventoryWarehouses = ref<string[]>([])
const inventoryWarehouseNames = ref<string[]>([])
const inventoryWarehousesLoading = ref(false)
const inventoryWarehousesError = ref('')
const inventorySettingsVisible = ref(false)
const inventoryStorageKey = computed(() => `upton-plm:procurement-inventory:${props.username || 'anonymous'}`)

function restoreInventoryScopes() {
  selectedInventoryWarehouses.value = null
  try {
    const saved = JSON.parse(readPlmStorage(window.localStorage, inventoryStorageKey.value) ?? 'null') as { warehouses?: unknown } | null
    if (Array.isArray(saved?.warehouses)) selectedInventoryWarehouses.value = saved.warehouses.filter((name): name is string => typeof name === 'string')
  } catch { /* 无法读取个人设置时采用默认五类仓库。 */ }
}

async function openInventorySettings() {
  const version = loadVersion
  inventoryWarehousesLoading.value = true
  inventoryWarehousesError.value = ''
  inventorySettingsVisible.value = true
  try {
    const response = await listMaterialInventory({ positiveStockOnly: false, page: 1, pageSize: 1 }, props.token)
    if (version !== loadVersion) return
    inventoryWarehouseNames.value = [...new Set(response.warehouseNames)].sort((a, b) => a.localeCompare(b, 'zh-CN'))
    draftInventoryWarehouses.value = selectedInventoryWarehouses.value === null
      ? inventoryWarehouseNames.value.filter(isDefaultInventoryWarehouse)
      : inventoryWarehouseNames.value.filter(name => selectedInventoryWarehouses.value!.includes(name))
  } catch (error) {
    if (version === loadVersion) inventoryWarehousesError.value = error instanceof Error ? error.message : '仓库清单加载失败，请重新打开'
  } finally { inventoryWarehousesLoading.value = false }
}

function saveInventoryScopes() {
  try {
    window.localStorage.setItem(inventoryStorageKey.value, JSON.stringify({ warehouses: draftInventoryWarehouses.value }))
    selectedInventoryWarehouses.value = [...draftInventoryWarehouses.value]
    inventorySettingsVisible.value = false
    ElMessage.success('库存汇总范围已保存到当前账号')
  } catch { ElMessage.error('库存汇总范围保存失败') }
}

function inventoryHint(row: ProjectProcurementTrackingItem) {
  if (isManufacturing(row)) return '制造中心合格数量减去已领用数量；这是当前批次合格待领用量，不是U9C仓库库存。'
  return `汇总范围：${(selectedInventoryWarehouses.value ?? inventoryScopes).join('、') || '未选择仓库'}；项目仓仅计入项目 ${row.projectCode}（含子项目）。${inventory.value[row.materialCode.trim()]?.hint ?? '暂无库存信息'}`
}
let loadVersion = 0
let inventoryLoadVersion = 0
let inventoryWorkers = 0
let inventoryQueue: Array<() => Promise<void>> = []
let inventoryRequests = new Map<string, Promise<void>>()

function drainInventoryQueue() {
  while (inventoryWorkers < 4 && inventoryQueue.length) {
    const task = inventoryQueue.shift()!
    inventoryWorkers++
    void task().finally(() => { inventoryWorkers--; drainInventoryQueue() })
  }
}

function loadVisibleInventory(items = pagedItems.value) {
  const version = inventoryLoadVersion
  const token = props.token
  for (const row of items) {
    if (isManufacturing(row)) continue
    const code = row.materialCode.trim()
    if (!code || inventory.value[code]) continue
    inventory.value[code] = { hint: '正在查询库存快照' }
    let completed!: () => void
    inventoryRequests.set(code, new Promise<void>(resolve => { completed = resolve }))
    inventoryQueue.push(async () => {
      try {
        const rows: U9InventoryRow[] = []
        let count = 0
        let total: number | undefined
        let refreshedAt: string | null | undefined
        for (let page = 1; ; page++) {
          if (version !== inventoryLoadVersion) return
          const response = await listMaterialInventory({ materialCode: code, positiveStockOnly: false, page, pageSize: 200 }, token)
          if (version !== inventoryLoadVersion) return
          if (total !== undefined && (response.total !== total || response.lastSuccessfulRefreshAt !== refreshedAt)) throw new Error('库存快照已变化，请重新刷新')
          total = response.total
          refreshedAt = response.lastSuccessfulRefreshAt
          for (const item of response.items) {
            if (item.materialCode !== code || !Number.isFinite(item.stockQuantity)) throw new Error('库存返回数据不完整')
            rows.push(item)
          }
          count += response.items.length
          if (count === total) break
          if (!response.items.length || count > total) throw new Error('库存明细不完整')
        }
        inventory.value[code] = !refreshedAt && !total
          ? { hint: '暂无成功同步的库存快照' }
          : { rows, hint: `U9C库存快照：按所选范围汇总现存量（库存单位，非可用量）；同料号各批次共用此库存，不可重复累加。最近全量刷新：${formatDate(refreshedAt, true)}` }
      } catch (error) {
        if (version === inventoryLoadVersion) inventory.value[code] = { hint: error instanceof Error ? `库存查询失败：${error.message}` : '库存查询失败' }
      } finally {
        completed()
      }
    })
  }
  drainInventoryQueue()
  return Promise.all(items.filter(row => !isManufacturing(row)).map(row => inventoryRequests.get(row.materialCode.trim())))
}
const page = ref(1)
const pageSize = ref(50)
const filterFields = [
  { key: 'brand', label: '品牌' },
  { key: 'purchaseRequisitionStatus', label: '请购状态' },
  { key: 'purchaseOrderStatus', label: '采购状态' },
  { key: 'buyerName', label: '采购员' },
] as const
type FilterKey = typeof filterFields[number]['key']
const multiFilterFields = filterFields.filter((field): field is Exclude<typeof filterFields[number], { key: 'brand' }> => field.key !== 'brand')
const filters = reactive({ keyword: '', brand: '', bomKind: '', purchaseRequisitionStatus: [] as string[], purchaseOrderStatus: [] as string[], buyerName: [] as string[], delayedOnly: false, movement: '', metric: '' as ProcurementMetric | '' })
function resetFilters(keepBomKind = false) {
  Object.assign(filters, { keyword: '', brand: '', bomKind: keepBomKind ? filters.bomKind : '', purchaseRequisitionStatus: [], purchaseOrderStatus: [], buyerName: [], delayedOnly: false, movement: '', metric: '' })
}
function selectMetric(metric: ProcurementMetric) {
  if (filters.metric === metric && metric !== 'ready') {
    filters.metric = ''
    return
  }
  resetFilters(true)
  filters.metric = metric
}
function showStockLabel(row: ProjectProcurementTrackingItem, key: string) {
  if (isManufacturing(row) || row.isWarehouseMovementRow) return false
  if (key === 'purchaseRequisitionStatus') return !row.purchaseRequisitionNumbers?.length && !!materialStockPlan(row.materialCode)
  if (key === 'purchaseOrderStatus') return !row.purchaseOrderNumbers?.length && !!materialStockPlan(row.materialCode)
  return false
}
const personKey = 'manufacturing-user:'
function filterLabel(value: string) {
  return value.startsWith(personKey) ? displayUserName(value.slice(personKey.length)) : value
}
function filterValues(row: ProjectProcurementTrackingItem, key: FilterKey) {
  if (key === 'purchaseRequisitionStatus' && row.isDemandCanceled) return ['已取消']
  if (showStockLabel(row, key)) return ['常备件']
  const value = String(manufacturingValue(row, key) ?? '').trim()
  if (key !== 'buyerName') return value ? [value] : []
  return value.split('；').map(name => name.trim()).filter(Boolean).map(name => row.manufacturing ? personKey + name : name)
}
function filterOptions(key: FilterKey) {
  return [...new Set(categoryItems.value.flatMap(row => filterValues(row, key)))].sort((a, b) => a.localeCompare(b, 'zh-CN'))
}
const brandOptions = computed(() => filterOptions('brand'))
const multiFilterOptions = computed(() => ({
  purchaseRequisitionStatus: filterOptions('purchaseRequisitionStatus'),
  purchaseOrderStatus: filterOptions('purchaseOrderStatus'),
  buyerName: filterOptions('buyerName'),
}))
const bomKindLabels: Record<string, string> = { Standard: '标准件', NonStandard: '非标件', Electrical: '电气件' }
function matchesBomKind(row: ProjectProcurementTrackingItem) {
  if (!filters.bomKind) return true
  return (row.bomKind ?? '').split(/[、，,;；]/).some(kind => (bomKindLabels[kind.trim()] ?? kind.trim()) === filters.bomKind)
}
// 卡片及其明细共用同一批需求行，统计范围跟随物料分类。
const categoryItems = computed(() => (result.value?.items ?? []).filter(matchesBomKind))
const procurementStats = computed(() => summarizeProcurementTracking(
  categoryItems.value,
  deliveryDay(new Date().toLocaleDateString('sv-SE', { timeZone: 'Asia/Shanghai' })),
))
function multiFilterSummary(field: typeof multiFilterFields[number]) {
  const selected = filters[field.key]
  if (field.key === 'buyerName' && selected.length) return selected.map(filterLabel).join('、')
  return !selected.length ? `全部${field.label}` : selected.length === 1 ? selected[0] : `${selected[0]} +${selected.length - 1}`
}
const filteredItems = computed(() => {
  const keyword = filters.keyword.trim().toLocaleLowerCase()
  return categoryItems.value.filter(row =>
    (!keyword || [row.materialCode, row.materialName, row.specification].some(value => value?.toLocaleLowerCase().includes(keyword)))
    && (!filters.brand || filterValues(row, 'brand').some(value => value.toLocaleLowerCase().includes(filters.brand.trim().toLocaleLowerCase())))
    && (!filters.metric || matchesProcurementMetric(procurementStats.value.followUp.get(row), filters.metric))
    && multiFilterFields.every(({ key }) => !filters[key].length || filterValues(row, key).some(value => filters[key].includes(value)))
    && (!filters.delayedOnly || hasDeliveryDelay(row))
    && (!['unreceived', 'both'].includes(filters.movement) || (isManufacturing(row) ? !isFullyReceived(row) : !movementFor(row, 'receiptQuantity')))
    && (!['unissued', 'both'].includes(filters.movement) || (isManufacturing(row) ? (row.manufacturing?.issuedQuantity ?? 0) < (row.quantity ?? 0) : !movementFor(row, 'issueQuantity'))))
})
const pageCount = computed(() => Math.max(1, Math.ceil(filteredItems.value.length / pageSize.value)))
const pagedItems = computed(() => sortedItems.value.slice((page.value - 1) * pageSize.value, page.value * pageSize.value))
const settingsVisible = ref(false)
const deliveryColumns = ['purchaseRequisitionDeliveryDate', 'purchaseDeliveryDate', 'latestDeliveryDate'] as const
type DeliveryColumn = typeof deliveryColumns[number]
const deliverySort = ref<{ prop: DeliveryColumn; order: 'ascending' | 'descending' } | null>(null)
const sortedItems = computed(() => {
  const items = filteredItems.value
  const sort = deliverySort.value
  if (!sort) return [...items]
  return [...items].sort((a, b) => {
    const left = deliveryDay(manufacturingValue(a,sort.prop) as string | null)
    const right = deliveryDay(manufacturingValue(b,sort.prop) as string | null)
    if (Number.isNaN(left)) return Number.isNaN(right) ? 0 : 1
    if (Number.isNaN(right)) return -1
    return (left - right) * (sort.order === 'ascending' ? 1 : -1)
  })
})

function changeDeliverySort({ prop, order }: { prop: string; order: 'ascending' | 'descending' | null }) {
  deliverySort.value = order && deliveryColumns.includes(prop as DeliveryColumn) ? { prop: prop as DeliveryColumn, order } : null
}
const defaultColumnKeys = columnDefinitions.filter(column => column.defaultVisible).map(column => column.key)
const visibleKeys = ref<ColumnKey[]>([...defaultColumnKeys])
const columnOrder = ref<ColumnKey[]>([])
const columnSettings = useColumnSettings(visibleKeys, columnOrder)
const { draftVisible, draftOrder } = columnSettings

const storageKey = computed(() => `upton-plm:procurement-columns:${props.username || 'anonymous'}`)
const hasManufacturing = computed(() => categoryItems.value.some(isManufacturing))
const manufacturingOnly = computed(() => hasManufacturing.value && categoryItems.value.every(isManufacturing))
const manufacturingColumns = ['dataSource','revision','supplier','productionReceivedAt']
const supportsPurchaseGap = computed(() => result.value?.canConfirmReturns != null
  || categoryItems.value.some(row => row.purchaseGap != null || row.purchaseExcess != null || row.returnReviewRequired || row.returnLines?.length))
const columns = computed(() => orderColumns(columnDefinitions, columnOrder.value).filter(column => visibleKeys.value.includes(column.key)
  && (column.key !== 'purchaseGap' || supportsPurchaseGap.value)
  && (hasManufacturing.value || !manufacturingColumns.includes(column.key))
  && (!manufacturingOnly.value || !['latestDeliveryDate', 'purchaseGap'].includes(column.key))))
const manufacturingDetail = ref<ProjectProcurementTrackingItem | null>(null), manufacturingDetailOpen = ref(false)
let manufacturingTarget: { releasePackageId: string; lineId: string } | undefined
function showManufacturing(row: ProjectProcurementTrackingItem) {
  const record = row.manufacturing
  if (!record) return
  manufacturingTarget = { releasePackageId: record.releasePackageId, lineId: record.lineId }
  manufacturingDetail.value = row
  manufacturingDetailOpen.value = true
}

function restoreColumns() {
  columnOrder.value = []
  visibleKeys.value = [...defaultColumnKeys]
  try {
    const saved = JSON.parse(readTablePreference(storageKey.value) ?? 'null') as { version?: number; order?: ColumnKey[]; visible?: ColumnKey[] } | null
    const allowed = new Set(columnDefinitions.map(column => column.key))
    const savedOrder = (saved?.order ?? []).filter((key, index, array) => allowed.has(key) && array.indexOf(key) === index)
    const savedVisible = (saved?.visible ?? []).filter(key => allowed.has(key))
    if ((saved?.version ?? 0) >= 5) columnOrder.value = savedOrder
    if (savedVisible.length) visibleKeys.value = savedVisible
    const savedVersion = saved?.version ?? 0
    if (saved && savedVersion < 6) {
      if (!visibleKeys.value.includes('purchaseGap')) visibleKeys.value.push('purchaseGap')
      if (columnOrder.value.length && !columnOrder.value.includes('purchaseGap')) {
        const position = columnOrder.value.indexOf('inventoryQuantity')
        columnOrder.value.splice(1 + (position >= 0 ? position : columnOrder.value.indexOf('quantity')), 0, 'purchaseGap')
      }
    }
    for (const key of manufacturingColumns as ColumnKey[]) if (saved && savedVersion < 4 && !visibleKeys.value.includes(key)) visibleKeys.value.push(key)
    if (saved && savedVersion < 2 && !savedOrder.includes('inventoryQuantity')) {
      if (!visibleKeys.value.includes('inventoryQuantity')) visibleKeys.value.push('inventoryQuantity')
    }
    for (const key of [
      'impactStage',
      'purchaseRequisitionCreatedAt',
      'buyerName',
      'receiptDate',
      'receiptQuantity',
      'issueDate',
      'issueQuantity',
    ] as const) {
      if (saved && savedVersion < 2 && !savedOrder.includes(key)) {
        if (!visibleKeys.value.includes(key)) visibleKeys.value.push(key)
      }
    }
    for (const key of ['assemblyStartDate', 'commissioningStartDate'] as const) {
      if (saved && savedVersion < 3 && !visibleKeys.value.includes(key)) visibleKeys.value.push(key)
    }
  } catch {
    // 无法读取个人浏览器设置时使用系统默认列。
  }
}

async function saveColumns() {
  if (!draftVisible.value.length) {
    ElMessage.warning('请至少保留一列')
    return
  }
  columnSettings.applyDraft()
  let synced: boolean
  try { synced = await writeTablePreference(storageKey.value, JSON.stringify({ version: 6, visible: visibleKeys.value, order: columnOrder.value })) }
  catch { ElMessage.error('列设置同步失败，当前选择已保留在本机，请重试保存。'); return }
  settingsVisible.value = false
  if (synced) ElMessage.success('采购跟踪列设置已保存到当前账号')
  else ElMessage.warning('列设置已保存在本机；服务器尚不支持账号同步，请升级后重新保存。')
}

function resetColumns() {
  columnSettings.setDraft(defaultColumnKeys)
}

const procurementNotice = computed(() => {
  const data = result.value
  if (!data || manufacturingOnly.value || !data.items.some(row => !isManufacturing(row))) return ''
  const running = data.procurementSyncStatus === 'Running'
  const reason = running ? '后台正在同步。' : data.lastRefreshError || ''
  if (!data.lastSuccessfulRefreshAt) return `${reason}暂无完整采购快照，请购、采购和出入库状态待核实。`
  if (!reason && !data.snapshotPredatesRelease) return ''
  const age = data.snapshotPredatesRelease ? '早于本项目最近一次采购物料发布，' : ''
  return `${reason}请购、采购和出入库数据截至 ${formatDate(data.lastSuccessfulRefreshAt, true)}，${age}暂未反映后续变化。`
})

// 仅在当前备料页核对版本。没有变化时不重读三类 BOM、库存和采购快照。
const pollInterval = 2500
const syncNotice = ref('')
const lastListSync = ref<{ time: string; count: number }>()
const liveRows = new Map<string, ProjectProcurementTrackingItem[]>()
let syncing: AbortController | undefined
let syncTimer: number | undefined
let bomStages = new Map<string, import('../types').BomItem['impactStage']>()
function syncKey(row: ProjectProcurementTrackingItem) {
  if (row.manufacturing) return `manufacturing:${row.manufacturing.releasePackageId}:${row.manufacturing.lineId}`
  return `${isManufacturing(row) ? 'manufacturing' : 'purchase'}:${row.materialCode.trim().toUpperCase()}`
}
function rowsBySyncKey(rows: ProjectProcurementTrackingItem[]) {
  const grouped = new Map<string, ProjectProcurementTrackingItem[]>()
  for (const row of rows) {
    const key = syncKey(row)
    const group = grouped.get(key)
    if (group) group.push(row)
    else grouped.set(key, [row])
  }
  return grouped
}
function replaceListRows(rows: ProjectProcurementTrackingItem[], updates: Map<string, ProjectProcurementTrackingItem[]>) {
  const visited = new Set<string>()
  return rows.flatMap(row => {
    const key = syncKey(row)
    if (!updates.has(key)) return [row]
    if (visited.has(key)) return []
    visited.add(key)
    return updates.get(key) ?? []
  }).map((row, index) => row.sequence === index + 1 ? row : { ...row, sequence: index + 1 })
}
function applyProgress(response: ProjectProcurementTrackingResult, preserveLive = true) {
  if (response.manufacturingVersion && response.projectId !== props.projectId) throw new Error('备料数据与当前项目不符，请重新打开项目。')
  const incoming = preserveLive && liveRows.size ? replaceListRows(response.items, liveRows) : response.items
  const items = incoming.map(item => {
    const key = `${item.bomKind}|${item.materialCode.trim().toLocaleLowerCase()}`
    return bomStages.has(key) ? { ...item, impactStage: bomStages.get(key) } : item
  })
  result.value = { ...response, items }
  const focus = manufacturingTarget
  if (focus && manufacturingDetailOpen.value) {
    manufacturingDetail.value = items.find(row => row.manufacturing?.releasePackageId === focus.releasePackageId
      && row.manufacturing.lineId === focus.lineId) ?? null
    if (!manufacturingDetail.value) manufacturingDetailOpen.value = false
  }
  syncNotice.value = ''
}
function closeManufacturing() {
  manufacturingTarget = undefined
  manufacturingDetail.value = null
  manufacturingDetailOpen.value = false
}
async function checkProgress() {
  const current = result.value
  if (syncing || loading.value || exporting.value || !current?.manufacturingVersion) return
  const version = loadVersion
  const controller = new AbortController()
  syncing = controller
  const timeout = window.setTimeout(() => controller.abort(), 10000)
  try {
    const stamp = await getManufacturingVersion(props.projectId, props.token, controller.signal)
    if (version !== loadVersion || current !== result.value) return
    if (stamp.manufacturingVersion !== current.manufacturingVersion) {
      const update = await getProjectProcurementTracking(props.projectId, props.token, controller.signal)
      if (version === loadVersion && current === result.value && !controller.signal.aborted) applyProgress(update)
    } else syncNotice.value = ''
  } catch (error) {
    if (version !== loadVersion) return
    if ([401,403,404].includes((error as {status?:number})?.status ?? 0)) {
      result.value = null
      lastListSync.value = undefined
      liveRows.clear()
      closeManufacturing()
      selectedFiles.value = null
      returnRow.value = null
      syncNotice.value = '项目或查看权限已变化，请重新打开备料。'
    } else syncNotice.value = '制造进度暂未同步，当前显示上次数据，稍后自动重试。'
  } finally {
    window.clearTimeout(timeout)
    if (syncing === controller) syncing = undefined
  }
}
function onReturn() { if (!document.hidden) void checkProgress() }

async function syncCurrentList() {
  const current = result.value
  if (loading.value || !current || !filteredItems.value.length) return
  const selected = new Map(filteredItems.value.map(row => [syncKey(row), row]))
  const purchaseCodes = [...selected.values()].filter(row => !isManufacturing(row)).map(row => row.materialCode.trim()).filter(Boolean)
  const hasLocal = [...selected.values()].some(isManufacturing)
  const version = loadVersion
  syncing?.abort()
  const controller = new AbortController()
  syncing = controller
  loading.value = true
  returnRow.value = null
  try {
    const [remote, local] = await Promise.all([
      purchaseCodes.length ? readLiveProcurementList(props.projectId, props.token, purchaseCodes, controller.signal) : null,
      hasLocal ? getProjectProcurementTracking(props.projectId, props.token, controller.signal) : null,
    ])
    if (version !== loadVersion || controller.signal.aborted) return
    if ([remote, local].some(response => response?.projectId && response.projectId !== props.projectId)) {
      throw new Error('备料数据与当前项目不符，请重新打开项目。')
    }
    const updates = rowsBySyncKey([...(remote?.items ?? []), ...(local?.items ?? []).filter(isManufacturing)])
    for (const key of updates.keys()) if (!selected.has(key)) updates.delete(key)
    for (const code of purchaseCodes) {
      if (!updates.has(`purchase:${code.toUpperCase()}`)) throw new Error('U9C 清单查询结果不完整，已保留当前数据。')
    }
    const merged = replaceListRows(current.items, updates)
    applyProgress({ ...current, items: merged }, false)
    for (const [key, items] of updates) if (key.startsWith('purchase:')) liveRows.set(key, items)
    if (remote?.lastSuccessfulRefreshAt) lastListSync.value = { time: remote.lastSuccessfulRefreshAt, count: purchaseCodes.length }
    ElMessage.success(remote ? `已同步当前清单 ${purchaseCodes.length} 种采购物料` : '已更新当前清单的制造进度')
  } catch (error) {
    controller.abort()
    if (version !== loadVersion) return
    if ([401, 403, 404].includes((error as {status?:number})?.status ?? 0)) {
      result.value = null
      lastListSync.value = undefined
      liveRows.clear()
      closeManufacturing()
      selectedFiles.value = null
      returnRow.value = null
    }
    ElMessage.error(error instanceof Error ? error.message : '清单同步失败，请稍后重试。')
  } finally {
    if (syncing === controller) syncing = undefined
    if (version === loadVersion) loading.value = false
  }
}

async function load(sameSessionOwner = false) {
  syncing?.abort()
  lastListSync.value = undefined
  liveRows.clear()
  syncNotice.value = ''
  // 同一人员开新窗口时会续期。先清除旧数据，仅凭发布包和行号在新授权结果里重新定位。
  if (sameSessionOwner && manufacturingDetailOpen.value) manufacturingDetail.value = null
  else closeManufacturing()
  const version = ++loadVersion
  returnRow.value = null
  selectedFiles.value = null
  inventoryLoadVersion += 1
  inventoryRequests = new Map()
  inventory.value = {}
  inventorySettingsVisible.value = false
  result.value = null
  loading.value = true
  try {
    const [response, currentBom] = await Promise.all([
      getProjectProcurementTracking(props.projectId, props.token),
      Promise.allSettled([
        listBom(props.projectId, 'Standard', props.token),
        listBom(props.projectId, 'NonStandard', props.token),
        listBom(props.projectId, 'Electrical', props.token),
      ]),
    ])
    const currentImpactByMaterialCode = new Map<string, BomItem['impactStage']>()
    for (const [index,request] of currentBom.entries()) {
      if (request.status !== 'fulfilled') continue
      for (const item of request.value) {
        const materialCode = item.drawingNumber.trim().toLocaleLowerCase()
        if (materialCode) currentImpactByMaterialCode.set(`${['标准件','非标件','电气件'][index]}|${materialCode}`, item.impactStage)
      }
    }
    if (version === loadVersion) {
      bomStages = currentImpactByMaterialCode
      applyProgress(response)
    }
  } catch (error) {
    if (version === loadVersion) {
      closeManufacturing()
      ElMessage.error(error instanceof Error ? error.message : '采购跟踪加载失败')
    }
  } finally {
    if (version === loadVersion) loading.value = false
  }
}

function formatDate(value?: string | null, withTime = false) {
  if (!value) return '—'
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return value
  return withTime
    ? date.toLocaleString('zh-CN', { hour12: false })
    : date.toLocaleDateString('zh-CN')
}

function formatNumber(value?: number | null) {
  if (value === null || value === undefined) return '—'
  return Number(value).toLocaleString('zh-CN', { maximumFractionDigits: 9 })
}

function statusType(status: string) {
  if (status === '线下执行' || status === '已暂停') return 'warning'
  if (status.includes('取消') || status.includes('未请购')) return 'danger'
  if (status.includes('未采购') || status.includes('审核') || status.includes('开立')) return 'warning'
  if (status.includes('关闭') || status.includes('核准') || status.includes('执行')) return 'success'
  return 'info'
}

function rowClassName({ row }: { row: ProjectProcurementTrackingItem }) {
  if (row.isDemandCanceled) return ''
  if (row.manufacturing?.flowStatus === 'Offline' || row.manufacturing?.flowStatus === 'Paused' || row.manufacturing?.status === '变更待处理') return 'is-procurement-warning'
  if (isManufacturing(row)) return isFullyReceived(row) ? '' : !row.manufacturing?.receivedAt ? 'is-procurement-missing'
    : !row.manufacturing.assignedQuantity ? 'is-procurement-warning' : procurementStats.value.followUp.get(row)?.overdue ? 'is-procurement-late' : ''
  if (row.isWarehouseMovementRow || isFullyReceived(row)) return ''
  if (!materialStockPlan(row.materialCode) && !row.purchaseRequisitionNumbers.length) return 'is-procurement-missing'
  if (!materialStockPlan(row.materialCode) && !row.purchaseOrderNumbers.length) return 'is-procurement-warning'
  if (row.latestDeliveryDate && (row.effectiveArrivedQuantity ?? row.arrivedQuantity) < (row.effectivePurchaseQuantity ?? row.purchaseQuantity)
    && new Date(row.latestDeliveryDate).getTime() < Date.now()) return 'is-procurement-late'
  return ''
}

function cellClassName({ row, column }: { row: ProjectProcurementTrackingItem; column: { property: string } }) {
  if (row.isWarehouseMovementRow || isFullyReceived(row)) return ''
  const required = deliveryDay(manufacturingValue(row,'purchaseRequisitionDeliveryDate') as string | null)
  const expected = deliveryDay(manufacturingValue(row,'purchaseDeliveryDate') as string | null)
  const latest = deliveryDay(manufacturingValue(row,'latestDeliveryDate') as string | null)
  const delayed = column.property === 'purchaseDeliveryDate' ? expected > required
    : column.property === 'latestDeliveryDate' && latest > required && latest > expected
  return delayed ? 'is-delivery-delay' : ''
}

function purchaseBatchKey(row: ProjectProcurementTrackingItem) {
  const lines = row.details.filter(detail => detail.kind === '采购' && !detail.isCanceled)
    .map(detail => [detail.documentNumber, detail.lineNumber]).sort()
  return lines.length ? JSON.stringify([row.projectCode, row.subprojectCode, row.materialCode, lines]) : null
}

const receivedByBatch = computed(() => {
  const batches = new Map<string, Map<string, number>>()
  for (const row of result.value?.items ?? []) {
    const key = purchaseBatchKey(row)
    if (!key) continue
    const receipts = batches.get(key) ?? new Map<string, number>()
    for (const movement of row.warehouseMovements ?? []) {
      if (movement.kind === 'RCV' && Number.isFinite(movement.quantity))
        receipts.set(JSON.stringify([movement.documentNumber, movement.lineNumber]), movement.quantity)
    }
    batches.set(key, receipts)
  }
  return new Map([...batches].map(([key, receipts]) => [key, [...receipts.values()].reduce((sum, quantity) => sum + quantity, 0)]))
})

function isFullyReceived(row: ProjectProcurementTrackingItem) {
  if (isManufacturing(row)) return isManufacturingReady(row)
  // The server includes project transfers once across all outstanding PO batches.
  if (typeof row.isFullyReceived === 'boolean') return row.isFullyReceived
  if (!(row.purchaseQuantity > 0)) return false
  const key = purchaseBatchKey(row)
  const received = key ? receivedByBatch.value.get(key) ?? 0
    : (row.warehouseMovements ?? []).filter(movement => movement.kind === 'RCV' && Number.isFinite(movement.quantity))
      .reduce((sum, movement) => sum + movement.quantity, 0)
  return received >= row.purchaseQuantity
}

function hasDeliveryDelay(row: ProjectProcurementTrackingItem) {
  if (isManufacturing(row)) return !!procurementStats.value.followUp.get(row)?.mismatch
  return row.hasDeliveryDelay ?? (deliveryDay(row.purchaseDeliveryDate) > deliveryDay(row.purchaseRequisitionDeliveryDate))
}

function percentText(rate: number | null) {
  return rate === null ? '—' : `${Math.round(rate * 1000) / 10}%`
}

interface ProcurementSummaryCard {
  key: 'ready' | 'risk' | 'exception' | 'pending'
  label: string
  value: string
  tone: string
  detail: { text: string; metric?: ProcurementMetric }[]
  title: string
}

const statsCards = computed<ProcurementSummaryCard[]>(() => {
  const stats = procurementStats.value
  const tone = (value: number) => value > 0 ? 'is-danger' : 'is-success'
  const nodeRisk = stats.assembly + stats.commissioning
  const pending = stats.pendingPurchase + stats.pendingManufacturing + stats.pendingReview
  return [
    {
      key: 'ready', label: '齐套进度', value: percentText(stats.total ? stats.complete / stats.total : null),
      tone: !stats.total ? '' : stats.complete === stats.total ? 'is-success' : 'is-warning',
      detail: [
        { text: `已齐套 ${stats.complete} 项`, metric: 'ready-complete' },
        { text: `未齐套 ${stats.total - stats.complete} 项`, metric: 'ready-incomplete' },
        { text: `需求 ${stats.total} 项` },
      ],
      title: '齐套率按有效需求行计算。采购件按有效到货数，制造件按检验合格数。点击卡片主体查看全部有效需求。',
    },
    {
      key: 'risk', label: '节点缺料风险', value: !nodeRisk && stats.unconfirmed ? '待确认' : String(nodeRisk),
      tone: nodeRisk ? 'is-danger' : stats.unconfirmed ? 'is-warning' : tone(0),
      detail: [
        { text: `装配 ${stats.assembly} 项`, metric: 'risk-assembly' },
        { text: `调试 ${stats.commissioning} 项`, metric: 'risk-commissioning' },
        { text: `待确认 ${stats.unconfirmed} 项`, metric: 'risk-unconfirmed' },
      ],
      title: '预计赶不上装配或调试的未齐套关键物料计入风险，缺交期或计划开始日期的列为待确认。点击小项可单独查看。',
    },
    {
      key: 'exception', label: '交期异常', value: String(stats.exceptions), tone: tone(stats.exceptions),
      detail: [
        { text: `已超期 ${stats.overdue} 项`, metric: 'overdue' },
        { text: `晚于需求 ${stats.mismatch} 项`, metric: 'mismatch' },
      ],
      title: '未齐套且已过承诺交期，或预计交期晚于需求日。同一物料行只计一次。点击查看明细。',
    },
    {
      key: 'pending', label: '待落实物料', value: String(pending), tone: tone(pending),
      detail: [
        { text: `采购 ${stats.pendingPurchase} 项`, metric: 'pending-purchase' },
        ...(!stats.pendingReview || stats.pendingManufacturing ? [{ text: `制造 ${stats.pendingManufacturing} 项`, metric: 'pending-manufacturing' as const }] : []),
        ...(stats.pendingReview ? [{ text: `退货待核实 ${stats.pendingReview} 项`, metric: 'pending-review' as const }] : []),
      ],
      title: '显示采购缺口、制造未接收或分配不足、退货待核实的物料。待核实物料不计入待采购。',
    },
  ]
})

function cellText(row: ProjectProcurementTrackingItem, key: ColumnKey) {
  if (key === 'buyerName' && row.manufacturing) return filterValues(row, 'buyerName').map(filterLabel).join('；') || '—'
  if (key === 'purchaseGap') {
    const value = purchaseBalanceValue(purchaseSummary(row))
    return typeof value === 'number' ? formatNumber(value) : value
  }
  if (key === 'purchaseRequisitionStatus' && row.isDemandCanceled) return '已取消'
  if (key === 'files') return row.files?.map(file => file.fileName).join('、') || '—'
  if (showStockLabel(row, key)) return '常备件'
  if (isMovementColumn(key)) return movementText(row, key)
  if (key === 'impactStage') return row.impactStage === 'Assembly' ? '装配' : row.impactStage === 'Commissioning' ? '调试' : '—'
  if (row.isWarehouseMovementRow && ['purchaseQuantity', 'arrivedQuantity', 'inventoryQuantity'].includes(key)) return '—'
  if (key === 'inventoryQuantity') {
    if (isManufacturing(row)) return formatNumber(manufacturingValue(row,key) as number)
    const rows = inventory.value[row.materialCode.trim()]?.rows
    return rows ? formatNumber(sumProcurementInventory(rows, row.projectCode, selectedInventoryWarehouses.value)) : '—'
  }
  const value = manufacturingValue(row,key,displayUserName)
  if (Array.isArray(value)) return value.length ? value.join('、') : '—'
  if (key === 'purchaseRequisitionCreatedAt' || key === 'purchaseRequisitionDeliveryDate' || key === 'purchaseDeliveryDate' || key === 'latestDeliveryDate'
    || key === 'assemblyStartDate' || key === 'commissioningStartDate' || key === 'productionReceivedAt') return isManufacturing(row) && (key === 'purchaseDeliveryDate' || key === 'latestDeliveryDate') && !value ? '待确认' : formatDate(value as string | null)
  if (key === 'quantity' || key === 'purchaseQuantity' || key === 'arrivedQuantity' || key === 'requestedQuantity' || key === 'approvedQuantity') return formatNumber(value as number)
  return value === null || value === undefined || value === '' ? '—' : String(value)
}

function movementFor(row: ProjectProcurementTrackingItem, key: MovementColumn) {
  return row.warehouseMovements?.find(movement => key.startsWith('receipt') ? movement.kind === 'RCV' || movement.kind === 'TRANSFER' || movement.kind === 'STOCKIN' : movement.kind === 'ISSUE' || movement.kind === 'MISC')
}

function movementText(row: ProjectProcurementTrackingItem, key: MovementColumn) {
  if (isManufacturing(row)) return key.endsWith('Quantity') ? formatNumber(manufacturingValue(row,key) as number) : formatDate(manufacturingValue(row,key) as string | null)
  const movement = movementFor(row, key)
  if (!movement) return '—'
  if (key.endsWith('Quantity')) return formatNumber(movement.quantity)
  const date = new Date(movement.date)
  if (Number.isNaN(date.getTime())) return '—'
  return date.toLocaleDateString('zh-CN', { timeZone: 'Asia/Shanghai' })
}

function movementHint(row: ProjectProcurementTrackingItem, key: MovementColumn) {
  if (isManufacturing(row)) return `${key.startsWith('receipt')?'制造中心检验合格':'制造中心实际领用'}记录；数量为有效批次累计，日期为最近一次记录，可查看制造明细核对分批数量与日期。`
  const movement = movementFor(row, key)
  return movement ? `${movement.kind === 'RCV' ? '标准收货·入库确认日期' : movement.kind === 'TRANSFER' ? '形态转换·转换后·日期' : movement.kind === 'STOCKIN' ? '库存领用·视同入库·确认日期' : movement.kind === 'ISSUE' ? '材料出库单·确认日期' : '杂发单·日期'}：${movement.documentNumber}，${movement.kind === 'TRANSFER' ? '子行' : '行'} ${movement.lineNumber}；${movementText(row, key)}` : ''
}

function movementTone(row: ProjectProcurementTrackingItem, key: MovementColumn) {
  if (!key.startsWith('receipt')) return ''
  const kind = movementFor(row, key)?.kind
  return kind === 'TRANSFER' ? 'is-transfer' : kind === 'STOCKIN' ? 'is-stockin' : ''
}

async function exportExcel() {
  if (exporting.value || loading.value || !sortedItems.value.length || !columns.value.length) return
  const version = loadVersion
  const exportColumns = [...columns.value]
  const items = [...sortedItems.value]
  const warehouses = selectedInventoryWarehouses.value === null ? null : [...selectedInventoryWarehouses.value]
  const projectCode = result.value?.subprojectCode || result.value?.projectCode || props.projectId
  exporting.value = true
  try {
    if (exportColumns.some(column => column.key === 'inventoryQuantity')) await loadVisibleInventory(items)
    if (version !== loadVersion) return
    const metadata = await getProjectExportMetadata(props.projectId, props.token)
    if (version !== loadVersion) return
    const rows = items.map(row => exportColumns.map(({ key }) => {
      if (key === 'purchaseGap') return purchaseBalanceValue(purchaseSummary(row))
      if (isMovementColumn(key)) {
        if (isManufacturing(row)) return key.endsWith('Quantity') ? manufacturingValue(row,key) as number : movementText(row,key)
        if (key.endsWith('Quantity')) return movementFor(row, key)?.quantity ?? '—'
        return movementText(row, key)
      }
      if (row.isWarehouseMovementRow && ['purchaseQuantity', 'arrivedQuantity', 'inventoryQuantity'].includes(key)) return '—'
      if (key === 'inventoryQuantity') {
        if (isManufacturing(row)) return manufacturingValue(row,key) as number
        const stock = inventory.value[row.materialCode.trim()]
        if (!stock?.rows) throw new Error(`${row.materialCode}：${stock?.hint ?? '库存未加载'}，请刷新后重试`)
        return sumProcurementInventory(stock.rows, row.projectCode, warehouses)
      }
      if (key === 'buyerName' && row.manufacturing) return cellText(row, key)
      const value=manufacturingValue(row,key)
      return typeof value === 'number' ? value : cellText(row, key)
    }))
    const date = new Date().toLocaleDateString('sv-SE', { timeZone: 'Asia/Shanghai' }).replaceAll('-', '')
    const sequenceKey = `upton-plm:material-status-export:${props.username}:${props.projectId}:${date}`
    const previousSequence = Number(readPlmStorage(window.localStorage, sequenceKey) ?? '0')
    if (!Number.isInteger(previousSequence) || previousSequence < 0 || previousSequence >= 99) throw new Error('当日导出流水号不可用或已达99次，请次日再导出')
    const sequence = previousSequence + 1
    window.localStorage.setItem(sequenceKey, String(sequence))
    downloadProcurementWorkbook(`${projectCode}_物料状态清单_${date}_${String(sequence).padStart(2, '0')}.xlsx`, exportColumns.map(column => column.label), rows, undefined, { ...metadata, title: manufacturingOnly.value ? '非标件制造跟踪清单' : '物料采购与制造跟踪清单', scope: `当前筛选结果 · ${items.length}条`, versionLabel: '数据时间', version: manufacturingOnly.value ? result.value?.manufacturingReadAt || '未读取' : result.value?.lastSuccessfulRefreshAt || '未同步' })
    ElMessage.success(`已导出 ${items.length} 条采购跟踪记录`)
  } catch (error) {
    if (version === loadVersion) ElMessage.error(error instanceof Error ? error.message : '采购跟踪导出失败')
  } finally {
    exporting.value = false
  }
}

watch([() => props.projectId, () => props.username, () => props.token], ([id, user, token], [previousId, previousUser]) => {
  const renewed = !!token && !!user && id === previousId && user === previousUser
  if (!renewed) { resetFilters(); page.value = 1 }
  void load(renewed)
})
watch(filters, () => { page.value = 1 })
watch([pagedItems, visibleKeys, loading], () => {
  if (!loading.value && visibleKeys.value.includes('inventoryQuantity')) void loadVisibleInventory()
}, { deep: true })
watch([pageSize, deliverySort], () => { page.value = 1 })
watch(pageCount, () => { page.value = Math.min(page.value, pageCount.value) })
watch(storageKey, restoreColumns)
watch(tablePreferenceVersion, () => { if (!settingsVisible.value) restoreColumns() })
watch(inventoryStorageKey, restoreInventoryScopes)
onMounted(() => {
  restoreColumns(); restoreInventoryScopes(); void load()
  syncTimer = window.setInterval(checkProgress, pollInterval)
  document.addEventListener('visibilitychange', onReturn)
  window.addEventListener('online', onReturn)
  window.addEventListener('focus', onReturn)
})
onBeforeUnmount(() => {
  window.clearInterval(syncTimer)
  document.removeEventListener('visibilitychange', onReturn)
  window.removeEventListener('online', onReturn)
  window.removeEventListener('focus', onReturn)
  syncing?.abort()
  loadVersion++
  inventoryLoadVersion++
})
</script>

<template>
  <section class="procurement-tracking pdm-panel pdm-loading-host" aria-label="采购跟踪">
    <SquareLoader v-if="loading" overlay label="正在加载采购跟踪" />
    <header class="procurement-tracking__heading">
      <div class="procurement-tracking__filters" role="group" aria-label="采购跟踪筛选">
      <SearchField><input v-model="filters.keyword" type="search" aria-label="搜索料号、名称、型号" placeholder="搜索料号、名称、型号" class="procurement-tracking__search"></SearchField>
      <input v-model="filters.brand" type="search" :list="`procurement-brands-${projectId}`" placeholder="全部品牌" aria-label="筛选品牌" class="procurement-tracking__brand-filter">
      <datalist :id="`procurement-brands-${projectId}`"><option v-for="brand in brandOptions" :key="brand" :value="brand" /></datalist>
      <label class="procurement-tracking__kind-filter">
        <select v-model="filters.bomKind" aria-label="筛选物料分类">
          <option value="">全部分类</option>
          <option value="标准件">标准件</option>
          <option value="非标件">非标件</option>
          <option value="电气件">电气件</option>
        </select>
      </label>
      <el-popover v-for="field in multiFilterFields" :key="field.key" placement="bottom-start" trigger="click" :width="190">
        <template #reference>
          <button type="button" class="procurement-tracking__multi-filter" :class="{ 'has-value': filters[field.key].length }" :aria-label="`筛选${field.label}`" :title="multiFilterSummary(field)">
            <span>{{ multiFilterSummary(field) }}</span>
          </button>
        </template>
        <div class="procurement-tracking__multi-options" :aria-label="`${field.label}多选项`">
          <label v-for="value in multiFilterOptions[field.key]" :key="value"><input v-model="filters[field.key]" type="checkbox" :value="value">{{ filterLabel(value) }}</label>
          <span v-if="!multiFilterOptions[field.key].length">暂无选项</span>
          <button v-if="filters[field.key].length" type="button" @click="filters[field.key] = []">清空</button>
        </div>
      </el-popover>
      <label class="procurement-tracking__kind-filter">
        <select v-model="filters.movement" aria-label="筛选出入库状态" :title="manufacturingOnly ? '制造件按检验合格与实际领用记录筛选' : hasManufacturing ? '采购件按出入库记录筛选，制造件按检验合格与实际领用记录筛选' : '按U9C出入库记录筛选'">
          <option value="">全部出入库</option>
          <option value="unreceived">未入库</option>
          <option value="unissued">未出库</option>
          <option value="both">未入库且未出库</option>
        </select>
      </label>
      <label class="procurement-tracking__delay-filter"><input v-model="filters.delayedOnly" type="checkbox" aria-label="延期">延期</label>
      <el-button @click="resetFilters()">重置筛选</el-button>
      </div>
      <div class="procurement-tracking__actions">
        <el-button type="primary" :loading="loading" :disabled="loading || !filteredItems.length"
          title="实时查询当前筛选结果中的采购物料，包含其他页" @click="syncCurrentList">同步</el-button>
        <MoreActions>
          <button type="button" class="pdm-secondary-action" @click="columnSettings.openDraft(); settingsVisible = true">列设置</button>
          <button v-if="projectWritable && !manufacturingOnly" type="button" class="pdm-secondary-action" @click="openInventorySettings">库存设置</button>
          <button v-if="projectExport" type="button" class="pdm-secondary-action"
            :aria-busy="exporting" :disabled="exporting || loading || !filteredItems.length || !columns.length" @click="exportExcel">{{ exporting ? '导出中…' : '导出 Excel' }}</button>
        </MoreActions>
      </div>
    </header>

    <el-alert v-if="syncNotice" :title="syncNotice" type="warning" :closable="false" show-icon />
    <el-alert v-if="procurementNotice" :title="procurementNotice" type="warning" :closable="false" show-icon />

    <div class="procurement-tracking__stats" role="group" aria-label="采购跟踪统计">
      <article v-for="card in statsCards" :key="card.key" class="pdm-stat-card procurement-stats-card"
        :class="card.tone" :data-metric="card.key" :title="card.title">
        <button type="button" class="pdm-chart-row-button procurement-stats-card__action"
          :aria-label="`${card.label}：${card.value}。${card.detail.map(line => line.text).join('，')}`"
          :aria-pressed="filters.metric === card.key" @click="selectMetric(card.key)"></button>
        <span class="procurement-stats-card__text">
          <span class="procurement-stats-card__label">{{ card.label }}</span>
          <small class="procurement-stats-card__detail">
            <template v-for="line in card.detail" :key="line.text">
              <button v-if="line.metric" type="button" class="pdm-chart-row-button procurement-stats-card__filter"
                :aria-label="`筛选${line.text}`" :aria-pressed="filters.metric === line.metric" @click="selectMetric(line.metric)">{{ line.text }}</button>
              <span v-else>{{ line.text }}</span>
            </template>
          </small>
        </span>
        <strong class="procurement-stats-card__value" :class="{ 'is-compact': card.value === '待确认' }">{{ card.value }}</strong>
      </article>
    </div>

    <el-table
      :key="columns.map(column => column.key).join(',')"
      :default-sort="deliverySort ?? undefined"
      :data="pagedItems"
      @sort-change="changeDeliverySort"
      :row-class-name="rowClassName"
      :cell-class-name="cellClassName"
      height="100%"
      stripe
      data-pdm-column-layout="scroll"
      class="procurement-tracking__table"
    >
      <template #empty>
        <div class="procurement-tracking__empty-tip">
          {{ result && !result.hasPublishedBom
            ? '当前项目尚无已发布的标准件、非标件或电气件BOM，发布后将自动进入采购跟踪。'
            : result?.items.length ? '没有符合筛选条件的记录' : '暂无采购跟踪数据' }}
        </div>
      </template>
      <el-table-column v-if="isProcurementRiskMetric(filters.metric)" key="material-risk" label="节点风险" width="112" align="center">
        <template #default="{ row }">
          <el-tag v-if="procurementStats.followUp.get(row)?.risk" :title="procurementStats.followUp.get(row)?.risk?.reason"
            :type="procurementStats.followUp.get(row)?.risk?.metric === 'risk-unconfirmed' ? 'warning' : 'danger'" size="small">
            {{ procurementStats.followUp.get(row)?.risk?.label }}
          </el-tag>
        </template>
      </el-table-column>
      <el-table-column
        v-for="column in columns"
        :key="column.key"
        :prop="column.key"
        :label="column.label"
        :sortable="deliveryColumns.includes(column.key as DeliveryColumn) ? 'custom' : false"
        :width="column.fixedWidth"
        :class-name="column.fixedWidth ? 'pdm-column-fixed-width' : undefined"
        :min-width="column.fixedWidth ? undefined : column.width / 2.5"
        :resizable="true"
        :align="column.align ?? 'left'"
        :show-overflow-tooltip="['files', 'purchaseGap', 'purchaseOrderNumbers'].includes(column.key) ? actionColumnTooltip : true"
      >
        <template #header><span :title="columnHint(column.key)">{{ column.label }}</span></template>
        <template #default="{ row }">
          <template v-if="column.key === 'files'"><button v-if="row.files?.length" type="button" class="pdm-bom-files-link procurement-tracking__files-link" :aria-label="`${row.materialCode} · 图纸附件`" @click="selectedFiles = row">查看（{{ row.files.length }}）</button><span v-else>—</span></template>
          <button v-else-if="column.key === 'purchaseGap' && (row.returnReviewRequired || purchaseSummary(row)?.returnLines?.length)"
            type="button" class="procurement-return-link" :class="{ 'is-pending': row.returnReviewRequired, 'is-excess': (purchaseSummary(row)?.purchaseExcess ?? 0) > 0 }"
            :title="row.returnReviewRequired ? '请先核对采购退货和补发记录，再决定是否下单' : gapHint"
            :aria-label="`${row.materialCode} 采购退货核实，补购缺口${cellText(row, column.key)}`"
            @click="openReturnReview(row)">{{ cellText(row, column.key) }}</button>
          <span v-else-if="column.key === 'purchaseGap' && (purchaseSummary(row)?.purchaseExcess ?? 0) > 0" class="is-excess">{{ cellText(row, column.key) }}</span>
          <span v-else-if="isMovementColumn(column.key)" class="procurement-tracking__movement" :class="movementTone(row, column.key)" :title="movementHint(row, column.key)">{{ movementText(row, column.key) }}</span>
          <el-tag v-else-if="column.key === 'purchaseRequisitionStatus' && row.isDemandCanceled" type="danger" size="small" title="该物料需求已在BOM正式发布中取消，历史请购、采购单据的实际状态保留在明细中。">已取消</el-tag>
          <span v-else-if="showStockLabel(row, column.key)" v-stocked-material="row.materialCode">常备件</span>
          <el-tag v-else-if="(column.key === 'purchaseRequisitionStatus' || column.key === 'purchaseOrderStatus') && !row.isWarehouseMovementRow" :type="statusType(String(manufacturingValue(row,column.key)))" size="small">{{ cellText(row,column.key) }}</el-tag>
          <el-button v-else-if="isManufacturing(row) && column.key === 'purchaseOrderNumbers'" link :aria-label="`查看${row.materialName}制造明细`" @click="showManufacturing(row)">{{ row.manufacturing?.batches.length ? cellText(row,column.key) : '查看制造明细' }}</el-button>
          <el-tag v-else-if="column.key === 'impactStage' && row.impactStage" :type="row.impactStage === 'Assembly' ? 'warning' : 'info'" size="small">{{ cellText(row, column.key) }}</el-tag>
          <PersonName v-else-if="column.key === 'buyerName'" :name="cellText(row, column.key)" />
          <span v-else-if="column.key === 'inventoryQuantity'" :title="inventoryHint(row)">{{ cellText(row, column.key) }}</span>
          <span v-else-if="column.key === 'materialName' || column.key === 'specification'" v-stocked-material="row.materialCode" :title="cellText(row, column.key)">{{ cellText(row, column.key) }}</span>
          <span v-else v-stocked-material.highlight="column.key === 'materialCode' ? row.materialCode : undefined" :title="cellText(row, column.key)">{{ cellText(row, column.key) }}</span>
        </template>
      </el-table-column>
    </el-table>

    <div class="procurement-tracking__pagination" aria-label="备料明细分页">
      <span class="procurement-tracking__updated" :title="hasManufacturing ? `制造数据读取：${formatDate(result?.manufacturingReadAt, true)}` : ''">{{ manufacturingOnly ? '制造读取' : '采购及出入库快照' }}：{{ formatDate(manufacturingOnly ? result?.manufacturingReadAt : result?.lastSuccessfulRefreshAt, true) }}</span>
      <span v-if="lastListSync">实时查询 {{ lastListSync.count }} 种物料 · {{ formatDate(lastListSync.time, true) }}</span>
      <span>共 {{ filteredItems.length }} 条<span v-if="result && filteredItems.length !== result.items.length">（全部 {{ result.items.length }} 条）</span></span>
      <template v-if="result?.items.length">
        <select v-model.number="pageSize" aria-label="备料明细每页条数"><option :value="30">30条/页</option><option :value="50">50条/页</option><option :value="100">100条/页</option><option :value="200">200条/页</option></select>
        <button type="button" class="pdm-secondary-action" aria-label="备料明细上一页" :disabled="page <= 1" @click="page -= 1">‹</button>
        <span>{{ page }} / {{ pageCount }}</span>
        <button type="button" class="pdm-secondary-action" aria-label="备料明细下一页" :disabled="page >= pageCount" @click="page += 1">›</button>
      </template>
    </div>

    <ProcurementReturnDialog v-if="returnRow" :row="returnRow" :project-id="projectId" :token="token"
      :can-edit="procurementReturnEdit && !!result?.canConfirmReturns && !liveRows.has(syncKey(returnRow))" @close="returnRow = null" @saved="returnSaved" />
    <el-dialog class="procurement-tracking-dialog" v-model="inventorySettingsVisible" title="库存汇总设置" width="520px" append-to-body>
      <p class="procurement-tracking__settings-note">打开时从最新库存快照更新全部仓库清单，可逐仓勾选。默认选择项目仓、呆滞仓、常备仓、退料仓、应急仓。项目仓仅统计当前项目号（含子项目），其他仓库汇总该仓现存量；库存快照不表示实时可用量。</p>
      <p v-if="inventoryWarehousesLoading">正在更新仓库清单…</p>
      <el-alert v-else-if="inventoryWarehousesError" :title="inventoryWarehousesError" type="error" :closable="false" />
      <p v-else-if="!inventoryWarehouseNames.length">当前库存快照暂无仓库。</p>
      <el-checkbox-group v-else v-model="draftInventoryWarehouses" aria-label="库存汇总仓库" class="procurement-tracking__warehouse-list">
        <el-checkbox v-for="name in inventoryWarehouseNames" :key="name" :value="name">{{ name }}</el-checkbox>
      </el-checkbox-group>
      <template #footer>
        <el-button :disabled="inventoryWarehousesLoading || !!inventoryWarehousesError" @click="draftInventoryWarehouses = inventoryWarehouseNames.filter(isDefaultInventoryWarehouse)">恢复默认</el-button>
        <el-button @click="inventorySettingsVisible = false">取消</el-button>
        <el-button type="primary" :disabled="inventoryWarehousesLoading || !!inventoryWarehousesError" @click="saveInventoryScopes">保存</el-button>
      </template>
    </el-dialog>

    <BomFilesDialog v-if="selectedFiles" :project-id="projectId" :row="{ drawingNumber: selectedFiles.materialCode, files: selectedFiles.files }" :token="token" :can-edit="false" procurement :procurement-supplement="selectedFiles.filesFromCurrentBom" @close="selectedFiles = null" />
    <el-dialog class="procurement-tracking-dialog" v-model="settingsVisible" title="采购跟踪列设置" width="520px" append-to-body>
      <div class="procurement-tracking__settings-body">
      <p class="procurement-tracking__settings-note">可选择显示列并调整顺序，保存后在不同客户端自动恢复；价格、税额、币种及其他财务信息不提供。</p>
      <ColumnSettingsList class="procurement-tracking__column-list" v-model:visible="draftVisible" v-model:order="draftOrder" :columns="columnDefinitions" />
      </div>
      <template #footer>
        <el-button @click="resetColumns">恢复默认</el-button>
        <el-button @click="settingsVisible = false">取消</el-button>
        <el-button type="primary" @click="saveColumns">保存</el-button>
      </template>
    </el-dialog>
    <el-drawer v-model="manufacturingDetailOpen" title="非标件制造明细" size="min(1100px, 95vw)" append-to-body>
      <p v-if="!manufacturingDetail && loading" role="status">正在重新核对项目权限和制造进度…</p>
      <template v-else-if="manufacturingDetail">
        <p>{{ manufacturingDetail.materialCode }} · {{ manufacturingDetail.materialName }} · {{ manufacturingDetail.specification }} · {{ manufacturingDetail.manufacturing?.revision || '无版次' }}</p>
        <p>发布包：{{ manufacturingDetail.releasePackageNumber }}　需求：{{ formatNumber(manufacturingDetail.quantity) }}　合格：{{ formatNumber((manufacturingDetail.manufacturing?.qualifiedQuantity ?? 0) - (manufacturingDetail.manufacturing?.concededQuantity ?? 0)) }}<template v-if="manufacturingDetail.manufacturing?.concededQuantity">　让步接收：{{ formatNumber(manufacturingDetail.manufacturing.concededQuantity) }}</template>　已领用：{{ formatNumber(manufacturingDetail.manufacturing?.issuedQuantity ?? 0) }}</p>
        <p v-if="manufacturingDetail.manufacturing">已分配：{{ formatNumber(manufacturingDetail.manufacturing.assignedQuantity) }}　待分配：{{ formatNumber(Math.max(0, (manufacturingDetail.quantity ?? 0) - manufacturingDetail.manufacturing.assignedQuantity)) }}</p>
        <p v-if="manufacturingDetail.manufacturing?.flowStatus === 'Offline'">线下执行，仅展示转线下前的制造记录。齐套按已记录的合格数量判断。</p>
        <p>制造状态：{{ manufacturingDetail.manufacturing?.status || '待生产接收' }}　生产接收：{{ formatDate(manufacturingDetail.manufacturing?.receivedAt,true) }}</p>
        <p>交货、交检不代表检验合格；合格待领用来自制造记录，不是U9C仓库库存。</p>
        <p v-if="!manufacturingDetail.manufacturing?.batches.length">尚未分配制造批次。</p>
        <section v-for="batch in manufacturingDetail.manufacturing?.batches" :key="batch.id" class="procurement-manufacturing-batch">
          <h3>{{ batch.route === 'Self' ? '自制' : '外协' }} · {{ batch.id.slice(0,8) }}　{{ batch.status }}</h3>
          <p>负责人：<PersonName :name="displayUserName(batch.assignee, '待分配')" />　供应商：{{ batch.supplier || '—' }}　承诺日期：{{ batch.promisedOn || '待确认' }}</p>
          <p>有效批次数量：{{ formatNumber(batch.quantity) }}　外协交货：{{ formatNumber(batch.deliveredQuantity) }}　已交检：{{ formatNumber(batch.submittedQuantity) }}　合格：{{ formatNumber(batch.qualifiedQuantity - (batch.concededQuantity ?? 0)) }}<template v-if="batch.concededQuantity">　让步接收：{{ formatNumber(batch.concededQuantity) }}</template>　已领用：{{ formatNumber(batch.issuedQuantity) }}</p>
          <template v-if="batch.external">
            <p class="procurement-manufacturing-progress">待首交 {{ formatNumber(batch.external.pendingDelivery) }}　待首收 {{ formatNumber(batch.external.pendingReceipt) }}　待首检 {{ formatNumber(batch.external.pendingInspection) }}　待重交／补交 {{ formatNumber(batch.external.pendingResubmit) }}　待重收 {{ formatNumber(batch.external.pendingReentry) }}　待复检 {{ formatNumber(batch.external.pendingReinspection) }}　报废 {{ formatNumber(batch.external.scrapped) }}</p>
            <p v-if="batch.external.holds?.length">其中暂停　<span v-for="hold in batch.external.holds" :key="hold.stage">{{ hold.stage }} {{ formatNumber(hold.quantity) }}　</span></p>
            <p v-if="batch.external.node">当前节点 {{ batch.external.node }}{{ batch.external.nodeLate ? '（逾期）' : '' }}　未关闭异常 {{ batch.external.issues }} 项　首交最近跟进 {{ batch.external.lastContact || '—' }}　下次跟进 {{ batch.external.nextContact || '—' }}</p>
            <table v-if="batch.external.rounds.length" class="procurement-manufacturing-history" aria-label="返工及补交进度">
              <thead><tr><th>轮次</th><th>返工</th><th>退货</th><th>重交</th><th>重收</th><th>已复检</th><th>本轮交期</th><th>最近跟进</th><th>下次跟进</th></tr></thead>
              <tbody><tr v-for="r in batch.external.rounds" :key="r.number">
                <td>第 {{ r.number }} 轮</td><td>{{ r.rework }}</td><td>{{ r.returned }}</td><td>{{ r.delivered }}</td><td>{{ r.received }}</td><td>{{ r.inspected }}</td>
                <td>{{ r.promise || '—' }}</td><td>{{ r.lastContact || '—' }}</td><td>{{ r.nextContact || '—' }}</td>
              </tr></tbody>
            </table>
          </template>
          <table class="procurement-manufacturing-history" aria-label="制造批次流转记录"><thead><tr><th>时间</th><th>操作</th><th>数量</th><th>操作人</th><th>备注</th></tr></thead><tbody><tr v-for="event in batch.history" :key="event.id"><td>{{ formatDate(event.occurredAt,true) }}</td><td>{{ event.operationName || productionMovementLabels[event.kind] || '流程记录' }}</td><td>{{ formatNumber(event.quantity) }}</td><td><PersonName :name="event.actorName || displayUserName(event.actor)" /></td><td>{{ productionMovementNote(event.note, event.kind, displayUserName) || '—' }}</td></tr></tbody></table>
        </section>
      </template>
    </el-drawer>
  </section>
</template>

<style scoped>
.procurement-return-link { color: var(--pdm-blue); font: inherit; cursor: pointer; padding: 0 4px; height: 24px; background: transparent; border: 0; border-radius: 999px; text-decoration: underline; text-underline-offset: 3px; }
.procurement-return-link.is-pending { color: var(--pdm-orange); }
.is-excess { color: var(--pdm-orange); font-weight: 600; }
.procurement-manufacturing-batch{overflow-x:auto;margin-top:14px;padding:12px;border:1px solid var(--pdm-border);border-radius:6px}.procurement-manufacturing-history{width:100%;border-collapse:collapse;font-size:12px}.procurement-manufacturing-history th,.procurement-manufacturing-history td{padding:7px;border-bottom:1px solid var(--pdm-border);text-align:left}
.procurement-tracking__heading{font-size:11px;--el-font-size-base:11px}
.procurement-tracking__heading :deep(.el-button){font-size:11px}
.procurement-tracking__filters{display:flex;flex-wrap:nowrap;align-items:center;gap:4px;flex:0 0 auto;margin:0;white-space:nowrap}
.procurement-tracking__brand-filter{height:30px;box-sizing:border-box;border:1px solid var(--pdm-border);border-radius:999px;background:var(--pdm-panel,var(--pdm-surface));color:var(--pdm-text);font:inherit;font-size:11px;padding:0 8px;min-width:0}
.procurement-tracking__brand-filter::-webkit-calendar-picker-indicator{display:none}
.procurement-tracking__kind-filter{display:flex;max-width:100%;box-sizing:border-box;align-items:center;color:var(--pdm-text);font:inherit;font-size:11px;min-width:0;cursor:pointer}
.procurement-tracking__kind-filter select{box-sizing:border-box;min-width:0;width:100%;height:100%;padding:0 5px;border:1px solid var(--pdm-border);border-radius:4px;background:var(--pdm-panel,var(--pdm-surface));color:inherit;font:inherit;font-size:11px;appearance:none;-webkit-appearance:none;cursor:pointer}
.procurement-tracking__kind-filter select:focus{outline:0}
.procurement-tracking__movement{white-space:pre-line;line-height:18px;display:block}
.procurement-tracking__movement.is-transfer{color:var(--pdm-orange)}
.procurement-tracking__movement.is-stockin{ color:var(--pdm-text)}
.procurement-tracking__search{height:30px;box-sizing:border-box;border:1px solid var(--pdm-border);border-radius:4px;background:var(--pdm-panel,var(--pdm-surface));color:var(--pdm-text);font:inherit;font-size:11px;padding:0 8px;min-width:0}
.procurement-tracking__multi-filter{display:flex;width:var(--pdm-procurement-filter-width);max-width:100%;height:30px;box-sizing:border-box;flex:0 0 var(--pdm-procurement-filter-width);align-items:center;padding:0 5px;border:1px solid var(--pdm-border);border-radius:4px;background:var(--pdm-panel,var(--pdm-surface));color:var(--pdm-text);font:inherit;font-size:11px;cursor:pointer}.procurement-tracking__multi-filter>span:first-child{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.procurement-tracking__multi-filter.has-value{border-color:var(--pdm-blue); color:var(--pdm-text)}.procurement-tracking__search{width:168px;max-width:100%;flex:0 0 168px}
.procurement-tracking { --pdm-procurement-filter-width: 96px; }

.procurement-tracking__filters :is(input[type="search"],select) { text-align: center; text-align-last: center; }
@layer pdm-button-sizing {
  :root body .procurement-tracking .procurement-tracking__heading,
  :root body .procurement-tracking .procurement-tracking__heading > .procurement-tracking__filters {
    flex-wrap: nowrap !important;
  }
  :root body .procurement-tracking .procurement-tracking__heading { overflow-x: auto !important; }
  :root body .procurement-tracking .procurement-tracking__heading > .procurement-tracking__filters { flex: 0 0 auto !important; }
  :root body .procurement-tracking__filters > button.procurement-tracking__multi-filter { padding-inline: 4px !important; }
  :root body .procurement-tracking__filters > :is(.procurement-tracking__brand-filter,.procurement-tracking__kind-filter,button.procurement-tracking__multi-filter) {
    box-sizing: border-box;
    flex: 0 0 var(--pdm-procurement-filter-width) !important;
    width: var(--pdm-procurement-filter-width) !important;
    height: var(--pdm-field-height, 28px) !important;
    justify-content: center;
    text-align: center;
    white-space: nowrap !important;
  }
}
.procurement-tracking__multi-options{display:grid;gap:7px;max-height:260px;overflow:auto}.procurement-tracking__multi-options label{display:flex;align-items:center;gap:7px;color:var(--pdm-text);font-size:11px}.procurement-tracking__multi-options>span{color:var(--pdm-muted);font-size:11px}.procurement-tracking__multi-options>button{justify-self:end;border:0;background:transparent; color:var(--pdm-text);font-size:11px;cursor:pointer}
.procurement-tracking__delay-filter{display:flex;align-items:center;gap:4px;font-size:11px;color:var(--pdm-text);white-space:nowrap}
.procurement-tracking__filters .el-button{height:30px;margin:0;white-space:nowrap}
.procurement-tracking__warehouse-list{display:flex;flex-direction:column;max-height:60vh;overflow:auto}
.procurement-tracking__pagination{display:flex;flex:0 0 auto;flex-wrap:wrap;align-items:center;justify-content:flex-end;gap:8px;padding:8px 10px;color:var(--pdm-muted);font-size:var(--pdm-font-size-caption);white-space:nowrap}
.procurement-tracking__pagination select{height:28px;padding:0 24px 0 8px;border:1px solid var(--pdm-border);border-radius:5px;background:var(--pdm-surface);color:var(--pdm-text)}
.procurement-tracking__pagination .pdm-secondary-action{width:60px;min-width:60px;height:var(--pdm-symbol-compact);min-height:var(--pdm-symbol-compact);padding:0}
.procurement-tracking{display:flex;flex-direction:column;min-width:0;min-height:0;height:100%;padding:8px 18px 18px}.procurement-tracking__heading{display:flex;overflow-x:auto;overflow-y:hidden;align-items:center;justify-content:flex-start;gap:5px;min-height:30px;flex-shrink:0;margin-bottom:6px;white-space:nowrap}.procurement-tracking__actions{display:flex;align-items:center;gap:5px;flex-shrink:0;white-space:nowrap}.procurement-tracking__actions :deep(.el-button){box-sizing:border-box;width:auto;min-width:60px;height:var(--pdm-button-default);min-height:var(--pdm-button-default);flex:0 0 60px;margin:0;padding:0 5px;white-space:nowrap}.procurement-tracking__table{min-height:0;flex:1 1 auto;margin-top:0}.procurement-tracking__settings-note{margin:0 0 12px;color:var(--pdm-muted);line-height:1.4}.procurement-tracking__column-list{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:0;border:1px solid var(--pdm-border-soft);border-radius:8px}.procurement-tracking__column-list :deep(.el-checkbox){box-sizing:border-box;width:100%;min-height:36px;margin:0;padding:7px 12px;border-bottom:1px solid var(--pdm-surface-muted)}.procurement-tracking__column-list :deep(.el-checkbox:nth-child(odd)){border-right:1px solid var(--pdm-surface-muted)}.procurement-tracking :deep(.is-procurement-late td.el-table__cell){background:var(--pdm-orange-soft)!important}@media(max-width:1000px){.procurement-tracking__heading{flex-wrap:nowrap}}

.procurement-tracking :deep(.el-button:not(.is-link):not(.is-circle):not(.el-button--text):not([aria-label])),:global(.procurement-tracking-dialog .el-button:not(.is-link):not(.is-circle):not(.el-button--text):not([aria-label])){box-sizing:border-box;width:60px;min-width:60px!important;flex:0 0 60px;padding-inline:3px!important;font-size:11px}
.procurement-tracking__multi-options>button{width:60px;min-width:60px}
.procurement-tracking__files-link { padding:0; border:0; background:transparent; box-shadow:none; color:var(--pdm-text); font:inherit; cursor:pointer; }
.procurement-tracking__files-link:hover,.procurement-tracking__files-link:focus-visible { outline:none; text-decoration:underline; }
</style>

<style scoped>
/* Fit the panel with single-line cells; overflow tooltips retain access to full text. */
.procurement-tracking__table { width: 100%; max-width: 100%; }
.procurement-tracking__table :deep(.cell) { min-width: 0; padding-right: 6px; padding-left: 6px; text-align: center; font-size: 11px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.procurement-tracking__table :deep(.cell.el-tooltip) { min-width: 0; max-width: 100%; }
.procurement-tracking__table :deep(.el-tag) { max-width: 100%; padding-right: 3px; padding-left: 3px; border: 0; background: transparent; font-size: 11px; }
.procurement-tracking__table :deep(.el-tag__content) { overflow: hidden; text-overflow: ellipsis; }
.procurement-tracking__empty-tip { position: static; transform: none; padding: 16px; line-height: 1.4; overflow-wrap: anywhere; }
.procurement-tracking :deep(td.el-table__cell.is-delivery-delay) { background: var(--pdm-danger-soft) !important; color: var(--pdm-danger); animation: procurement-delivery-delay 2s ease-in-out infinite; }
@keyframes procurement-delivery-delay {
  0%, 100% { box-shadow: inset 0 0 0 100vmax transparent; }
  50% { box-shadow: inset 0 0 0 100vmax var(--pdm-danger-border); }
}
@media (prefers-reduced-motion: reduce) {
  .procurement-tracking :deep(td.el-table__cell.is-delivery-delay) { animation: none; }
}
.procurement-tracking { container: procurement / inline-size; }
.procurement-tracking__heading:has(+ .procurement-tracking__stats) { margin-bottom: 0; }
.procurement-tracking .procurement-tracking__stats[role="group"] { grid-template-columns: repeat(4, minmax(0, 1fr)); grid-auto-rows: 1fr; }
@container procurement (max-width: 860px) {
  .procurement-tracking .procurement-tracking__stats[role="group"] { grid-template-columns: repeat(2, minmax(0, 1fr)); }
}
@container procurement (max-width: 430px) {
  .procurement-tracking .procurement-tracking__stats[role="group"] { grid-template-columns: minmax(0, 1fr); }
}
.procurement-tracking .procurement-tracking__stats > .procurement-stats-card { position: relative; height: auto; min-height: 56px; max-height: none; font-family: inherit; }
.procurement-stats-card__action {
  position: absolute; inset: 0; z-index: 1; border: 0; border-radius: inherit; padding: 0; background: transparent; cursor: pointer;
}
.procurement-stats-card__action:is(:hover, :focus-visible, [aria-pressed="true"]) {
  outline: 1px solid var(--pdm-theme-accent); outline-offset: -2px;
}
.procurement-tracking__stats .procurement-stats-card > .procurement-stats-card__text {
  flex-direction: column; align-items: flex-start; gap: 2px;
}
.procurement-tracking__stats .procurement-stats-card__text::before { content: none; }
.procurement-stats-card__detail { display: flex; flex-wrap: wrap; align-items: center; gap: 0 8px; color: var(--pdm-muted); font-size: var(--pdm-font-size-caption); line-height: 15px; }
.procurement-stats-card__detail > span { white-space: nowrap; }
.procurement-stats-card__filter {
  position: relative; z-index: 2; min-height: 24px; padding: 0 6px; border: 0; border-radius: 999px;
  background: var(--pdm-surface-muted); color: var(--pdm-text); font: inherit; white-space: nowrap; cursor: pointer;
}
.procurement-stats-card__filter:is(:hover, :focus-visible, [aria-pressed="true"]) {
  background: var(--pdm-theme-accent-soft); outline: 1px solid var(--pdm-theme-accent); outline-offset: -1px;
}
.procurement-stats-card > .procurement-stats-card__value { flex: 0 0 auto; }
.procurement-tracking__stats .procurement-stats-card > .procurement-stats-card__value.is-compact { font-size: var(--pdm-font-size-heading); }
</style>

<style scoped>
@layer pdm-button-sizing {
  :root body .procurement-tracking .procurement-tracking__heading,
  :root body .procurement-tracking .procurement-tracking__heading :deep(:is(button,input,select,label,span,small)),
  :root body .procurement-tracking .procurement-tracking__heading :deep(button::after) { font-size:13px !important; }
}
</style>
