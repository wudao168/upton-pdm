<script setup lang="ts">
import { u9UnitName } from '../u9Units'
import StockCycleDialog from './StockCycleDialog.vue'
import { cycleAdvice, cycleFilters, cycleInsufficientReason, cycleLabels, daysLabel } from '../stockCycle'
import SearchField from './SearchField.vue'
import { hasStandardCategorySelection, useRememberedStandardCategory } from '../standardCategoryPreference'
import { computed, nextTick, onBeforeUnmount, reactive, ref, watch } from 'vue'
import { ElMessageBox } from 'element-plus'
import { addStockedMaterials, listMaterialPage, listMaterialStockPlans, listStandardLibraryCategories, listStockedMaterials,
  maintainStockedMaterial, materialAttachmentObjectUrl, readStockedMaterialPlan, refreshStockedMaterials, removeStockedMaterial } from '../api'
import { refreshMaterialStockPlans } from '../materialStockPlans'
import { ElMessage } from '../statusMessage'
import { formalStockedMaterial, stockSyncLabel, stockTime, type StockedMaterialPage, type StockedMaterialRow } from '../stockedMaterials'
import type { PdmMaterial, StandardLibraryCategory } from '../types'
import { userErrorMessage } from '../userErrorMessage'
import MaterialImagePreview from './MaterialImagePreview.vue'
import StandardCategoryFilter from './StandardCategoryFilter.vue'
import { standardCategoryRevision } from '../standardLibraryCategories'

const props = defineProps<{ token: string; active?: boolean; canManage: boolean; includeInactiveCategories?: boolean; shortageRequest?: number }>()
type TreeNode = StandardLibraryCategory & { children: TreeNode[]; disabled: boolean }
type SelectionTable = { clearSelection: () => void; toggleRowSelection: (row: PdmMaterial, selected: boolean) => void }
const cycleDialog = ref<InstanceType<typeof StockCycleDialog>>()
const lowOnly = ref(false)
const cycleFilter = ref('')
const categories = ref<StandardLibraryCategory[]>([]), result = ref<StockedMaterialPage | null>(null)
const loading = ref(false), refreshing = ref(false), error = ref(''), query = ref(''), brand = ref('')
const categoryId = useRememberedStandardCategory('stocked-materials')
const page = ref(1), pageSize = ref(50), selected = ref<StockedMaterialRow[]>([]), removing = ref(false)
const table = ref<{ clearSelection: () => void } | null>(null)
const coverUrls = reactive<Record<string, string>>({}), preview = ref<{ materialId: string; initialId: string } | null>(null)
let loadVersion = 0
let loadedCategoryRevision = -1
const rows = computed(() => result.value?.items ?? [])
const brands = computed(() => [...new Set(rows.value.map(item => item.material.brand).filter((value): value is string => !!value))].sort())
const tree = computed(() => {
  const nodes = new Map(categories.value.map(item => [item.id, { ...item, children: [], disabled: !item.isActive } as TreeNode]))
  const roots: TreeNode[] = []
  for (const node of nodes.values()) { const parent = node.parentId ? nodes.get(node.parentId) : null; if (parent) parent.children.push(node); else roots.push(node) }
  return roots
})
function message(reason: unknown, fallback: string) { return userErrorMessage(reason instanceof Error ? reason.message : fallback) }
function releaseCovers() { for (const url of Object.values(coverUrls)) if (url.startsWith('blob:')) URL.revokeObjectURL(url); for (const key of Object.keys(coverUrls)) delete coverUrls[key] }
async function loadCovers(items: StockedMaterialRow[], token: string, version: number) {
  const covers = items.flatMap(row => row.coverImage ? [{ materialId: row.material.id, imageId: row.coverImage.id }] : [])
  const maxConcurrent = 4
  let next = 0
  async function worker() {
    while (version === loadVersion && next < covers.length) {
      const { materialId, imageId } = covers[next++]!
      try {
        const url = await materialAttachmentObjectUrl(materialId, imageId, token, 120)
        if (version === loadVersion) coverUrls[materialId] = url
        else if (url.startsWith('blob:')) URL.revokeObjectURL(url)
      } catch { /* 封面失败不阻塞库存数据。 */ }
    }
  }
  await Promise.all(Array.from({ length: Math.min(maxConcurrent, covers.length) }, worker))
}
async function load(refreshCategories = true) {
  const version = ++loadVersion; loading.value = true; error.value = ''
  const token = props.token
  const category = categoryId.value
  const revision = standardCategoryRevision.value
  const filters = { lowOnly: lowOnly.value || undefined, query: query.value, brand: brand.value, cycle: cycleFilter.value || undefined, page: page.value, pageSize: pageSize.value }
  try {
    const catalog = refreshCategories || loadedCategoryRevision !== revision
      ? listStandardLibraryCategories(token, props.includeInactiveCategories || undefined)
      : Promise.resolve(categories.value)
    const rowsRequest = category ? catalog.then(categoryRows => {
      if (version !== loadVersion) return
      if (!hasStandardCategorySelection(category, categoryRows, props.includeInactiveCategories)) {
        categoryId.value = ''
        page.value = 1
      }
      return listStockedMaterials({ ...filters, categoryId: categoryId.value, page: page.value }, token)
    }) : listStockedMaterials(filters, token)
    const [categoryRows, data] = await Promise.all([catalog, rowsRequest])
    if (!data || version !== loadVersion) return
    categories.value = categoryRows
    loadedCategoryRevision = revision
    result.value = data; selected.value = []; table.value?.clearSelection(); releaseCovers()
    void loadCovers(data.items, props.token, version)
  } catch (reason) {
    if (version === loadVersion) {
      result.value = null; selected.value = []; releaseCovers(); cycleFilter.value = ''
      error.value = message(reason, '常备件列表加载失败，请重试。')
    }
  }
  finally { if (version === loadVersion) loading.value = false }
}
function search() { page.value = 1; void load(false) }
function ratingLabel(row: StockedMaterialRow) { return row.cycle ? cycleLabels[row.cycle.rating] : '—' }
function selectCycle(filter: string) { cycleFilter.value = filter === 'all' ? '' : filter; search() }
async function optimize() {
  if (!props.canManage || loading.value || refreshing.value) return
  if (selected.value.length) {
    const formal = selected.value.filter(item => item.cycle)
    if (!formal.length) { ElMessage.warning('请选择正式常备件。'); return }
    if (formal.length !== selected.value.length) ElMessage.warning('已跳过草稿，仅核算正式常备件。')
    cycleDialog.value?.optimize(formal)
    return
  }
  if (cycleFilter.value !== 'review') {
    cycleFilter.value = 'review'; page.value = 1; await load(false)
  }
  if (rows.value.length) cycleDialog.value?.optimize(rows.value)
  else if (!error.value) ElMessage.warning('当前范围内没有待复核项，可勾选正式常备件单独核算。')
}
async function plansChanged() {
  await load()
  await refreshMaterialStockPlans(() => listMaterialStockPlans(props.token))
}
function selectCategory(id: string) { categoryId.value = id; search() }
async function refresh(manual = false) {
  if (refreshing.value || manual && !result.value?.canSynchronize) return
  refreshing.value = true; error.value = ''
  try { await refreshStockedMaterials(props.token); await load(); if (result.value?.lastError) ElMessage.warning(result.value.lastError); else ElMessage.success('U9C常备件已同步，库存规划及现存量已回读') }
  catch (reason) { await load(); error.value = message(reason, '回读失败，已保留上次成功数据。') }
  finally { await refreshMaterialStockPlans(() => listMaterialStockPlans(props.token)); refreshing.value = false }
}
async function remove() {
  const selection = [...selected.value]
  try { await ElMessageBox.confirm(`取消所选${selection.length}项常备并从全部常备目录移除？将同步把U9C安全库存量设为0，恢复MRP规划、清空规划时机和补货方法、取消按需求货主补货，回查成功后再移除；再订货量、标准库收录和料品主档保留。`, '取消常备并移除', { type: 'warning' }) } catch { return }
  removing.value = true; error.value = ''
  try {
    for (const row of selection) {
      await removeStockedMaterial(row.material.id, undefined, props.token)
    }
    await load(); if (!rows.value.length && page.value > 1) { page.value = Math.max(1, Math.ceil((result.value?.total ?? 0) / pageSize.value)); await load() }
    ElMessage.success('已确认U9C安全库存量为0、四项规划设置已恢复，并移除常备件收录')
  } catch (reason) { await load(); error.value = message(reason, '移除未完成，请刷新核对。') }
  finally { await refreshMaterialStockPlans(() => listMaterialStockPlans(props.token)); removing.value = false }
}

const addOpen = ref(false), adding = ref(false), eligibleQuery = ref(''), eligibleBrand = ref(''), eligible = ref<PdmMaterial[]>([])
const picked = ref<PdmMaterial[]>([]), targetIds = ref<string[]>([]), eligibleLoading = ref(false), addError = ref('')
const eligiblePage = ref(1), eligiblePageSize = ref(20), eligibleTotal = ref(0), eligibleBrands = ref<string[]>([])
const selectionTable = ref<SelectionTable | null>(null), addTree = ref<{ setCheckedKeys: (keys: string[]) => void } | null>(null)
let searchTimer: ReturnType<typeof setTimeout> | undefined, searchController: AbortController | undefined
let restoringSelection = false
const visibleEligibleBrands = computed(() => [...new Set([...eligibleBrands.value, ...(eligibleBrand.value ? [eligibleBrand.value] : [])])])
async function openAdd() {
  eligibleQuery.value = ''; eligibleBrand.value = ''; eligible.value = []; picked.value = []; targetIds.value = categoryId.value ? [categoryId.value] : []; addError.value = ''; addOpen.value = true
  eligiblePage.value = 1; eligiblePageSize.value = 20; eligibleTotal.value = 0; eligibleBrands.value = []
  await nextTick(); selectionTable.value?.clearSelection(); addTree.value?.setCheckedKeys(targetIds.value)
}
function cancelSearch() { clearTimeout(searchTimer); searchController?.abort(); eligibleLoading.value = false }
async function showEligibleRows(rows: PdmMaterial[], signal: AbortSignal) {
  restoringSelection = true
  try {
    eligible.value = rows
    await nextTick()
    if (signal.aborted) return
    const selectedIds = new Set(picked.value.map(item => item.id))
    for (const item of rows) {
      if (selectedIds.has(item.id)) selectionTable.value?.toggleRowSelection(item, true)
    }
  } finally {
    restoringSelection = false
  }
}
async function loadEligiblePage() {
  cancelSearch()
  if (!addOpen.value || !props.token) return
  addError.value = ''
  const controller = new AbortController(); searchController = controller; eligibleLoading.value = true
  try {
    const query = eligibleQuery.value.trim(), brand = eligibleBrand.value
    if (!query && !brand) {
      eligibleTotal.value = 0
      eligibleBrands.value = []
      await showEligibleRows([], controller.signal)
      return
    }
    const data = await listMaterialPage(props.token, {
      query, brand, page: eligiblePage.value, pageSize: eligiblePageSize.value, picker: { type: 'stockedMaterial' },
    }, controller.signal)
    if (controller.signal.aborted) return
    eligibleTotal.value = data.total
    eligibleBrands.value = data.brandOptions ?? []
    await showEligibleRows(data.items, controller.signal)
  } catch (reason) {
    if (controller.signal.aborted) return
    eligibleTotal.value = 0
    addError.value = message(reason, '料品搜索失败，请重试。')
    await showEligibleRows([], controller.signal)
  } finally {
    if (!controller.signal.aborted) eligibleLoading.value = false
  }
}
function searchEligible() {
  eligiblePage.value = 1
  return loadEligiblePage()
}
function queueSearch() {
  cancelSearch()
  if (!addOpen.value) return
  eligibleLoading.value = true
  searchTimer = setTimeout(searchEligible, 300)
}
function updatePicked(selection: PdmMaterial[]) {
  if (restoringSelection) return
  const visible = new Set(eligible.value.map(row => row.id))
  picked.value = [...picked.value.filter(item => !visible.has(item.id)), ...selection.filter(item => visible.has(item.id))]
}
function unpick(row: PdmMaterial) { picked.value = picked.value.filter(item => item.id !== row.id); const visible = eligible.value.find(item => item.id === row.id); if (visible) selectionTable.value?.toggleRowSelection(visible, false) }
async function add() {
  adding.value = true; addError.value = ''
  try { await addStockedMaterials(targetIds.value, picked.value.map(item => item.id), props.token); addOpen.value = false; page.value = 1; await load(); ElMessage.success('已加入常备草稿，可维护库存参数后保存生效') }
  catch (reason) { addError.value = message(reason, '加入常备件失败，请刷新核对。') }
  finally { adding.value = false }
}
watch(eligibleQuery, queueSearch)
watch(eligibleBrand, queueSearch)
watch(addOpen, value => { if (!value) cancelSearch() })
watch(() => props.token, () => { addOpen.value = false; cancelSearch() })

const editing = ref<StockedMaterialRow | null>(null), editorOpen = ref(false), saving = ref(false), editorError = ref('')
const maintaining = ref(false)
const form = reactive({ safetyStockQuantity: 0, reorderQuantity: 0 })
async function maintain() {
  const row = selected.value[0]; if (!row || maintaining.value || !props.canManage) return
  maintaining.value = true; error.value = ''
  try {
    const snapshot = await readStockedMaterialPlan(row.material.id, props.token)
    editing.value = { ...row, snapshot }; form.safetyStockQuantity = snapshot.plan?.safetyStockQuantity ?? 0; form.reorderQuantity = snapshot.plan?.reorderQuantity ?? 0
    await load(); await refreshMaterialStockPlans(() => listMaterialStockPlans(props.token))
    editorError.value = ''; editorOpen.value = true
  } catch (reason) { error.value = message(reason, '库存规划读取失败，请检查U9C连接后重新维护。') }
  finally { maintaining.value = false }
}
async function savePlan() {
  if (!editing.value || saving.value) return
  if (!Number.isFinite(form.safetyStockQuantity) || !Number.isFinite(form.reorderQuantity) || form.safetyStockQuantity < 0 || form.reorderQuantity < 0) {
    editorError.value = '请填写有效的安全库存量和再订货量，均须为非负数。'; return
  }
  saving.value = true; editorError.value = ''
  try {
    await maintainStockedMaterial(editing.value.material.id, { ...form, expectedSyncedAt: editing.value.snapshot.plan?.syncedAt ?? null }, props.token)
    editorOpen.value = false; ElMessage.success('库存参数已同步U9C并回查，安全库存量为0时保留草稿'); await load(); await refreshMaterialStockPlans(() => listMaterialStockPlans(props.token))
  } catch (reason) { editorError.value = message(reason, '保存未完成，请刷新回查U9C结果后重试。') }
  finally { saving.value = false }
}
watch(() => [props.token, props.includeInactiveCategories], () => {
  loadedCategoryRevision = -1
  categories.value = []
  loadVersion++; cycleDialog.value?.reset(); cycleFilter.value = ''; result.value = null; selected.value = []; page.value = 1
  editorOpen.value = false; editing.value = null; releaseCovers()
})
watch(() => props.canManage, () => cycleDialog.value?.reset())
watch(() => props.shortageRequest, request => {
  if (!request) return
  lowOnly.value = true
  query.value = brand.value = categoryId.value = cycleFilter.value = ''
  page.value = 1
}, { immediate: true })
watch(() => [props.token, props.includeInactiveCategories, props.active, props.shortageRequest], () => { if (props.active !== false) void load() }, { immediate: true })
onBeforeUnmount(() => { loadVersion++; cancelSearch(); releaseCovers() })
</script>

<template>
  <section class="stocked-materials" aria-label="常备件">
    <StandardCategoryFilter class="stocked-tree" :categories="categories" :model-value="categoryId" aria-label="常备件分类筛选" :include-inactive="includeInactiveCategories" :show-unclassified-placeholder="false" @update:model-value="selectCategory" />
    <main class="stocked-content pdm-panel pdm-project-table-panel">
      <div class="stocked-toolbar"><el-button :loading="loading" :disabled="refreshing" @click="load()">刷新</el-button><el-button type="primary" :disabled="!canManage || refreshing" @click="openAdd">新增常备件</el-button><el-button :disabled="!canManage || selected.length !== 1 || refreshing || maintaining" :loading="maintaining" @click="maintain">维护</el-button><el-button type="danger" plain :disabled="!canManage || !selected.length || refreshing" :loading="removing" @click="remove">移除</el-button>
        <el-button v-if="canManage && result?.cycles" data-pdm-primary type="primary" :disabled="loading || refreshing" title="核算勾选项，未勾选时筛出待复核项并打开当前页" @click="optimize">库存参数优化</el-button>
        <div class="stocked-filters"><el-checkbox v-model="lowOnly" @change="search">仅低库存</el-checkbox><el-select v-model="brand" aria-label="筛选常备件品牌" filterable clearable placeholder="品牌"><el-option v-for="item in brands" :key="item" :value="item" :label="item" /></el-select><SearchField @search="search"><input v-model="query" type="search" maxlength="128" aria-label="搜索常备件" placeholder="名称/料号/型号/品牌" @keydown.enter.prevent="search" /></SearchField><el-button type="primary" :loading="refreshing" :disabled="!result?.canSynchronize || loading" :title="result?.canSynchronize ? '从U9C同步全部常备件及库存数据' : '当前账号没有立即同步权限'" @click="refresh(true)">{{ refreshing ? '同步中…' : '立即同步' }}</el-button></div>
      </div>
      <p v-if="error || result?.lastError" class="stocked-error" role="alert">{{ error || result?.lastError }}</p>
      <template v-if="result?.cycles">
        <nav class="cycle-filters" aria-label="采购周期筛选">
          <button v-for="[key, label] in cycleFilters" :key="key" type="button" :aria-pressed="(cycleFilter || 'all') === key"
            :disabled="loading || refreshing" @click="selectCycle(key)">{{ label }} <b>{{ result.cycles.counts[key] }}</b></button>
          <button type="button" :aria-pressed="cycleFilter === 'review'" :disabled="loading || refreshing" @click="selectCycle('review')">待复核 <b>{{ result.cycles.counts.review }}</b></button>
          <span>采购截至 {{ result.cycles.through ?? '—' }} · 目标 {{ result.cycles.settings.minDays }}～{{ result.cycles.settings.maxDays }} 天 · {{ result.cycles.settings.idleDays }} 天未采购单独提醒</span>
        </nav>
        <p v-if="result.cycles.notice" class="cycle-notice" role="status">{{ result.cycles.notice }}</p>
        <StockCycleDialog ref="cycleDialog" :token="token" :summary="result.cycles" :can-manage="canManage" @changed="plansChanged" />
      </template>
      <div class="stocked-summary"><span>正式 {{ result?.formalCount ?? rows.filter(formalStockedMaterial).length }} 项 · 草稿 {{ result?.draftCount ?? rows.filter(row => !formalStockedMaterial(row)).length }} 项 · 仅常备管理 {{ result?.managementOnlyCount ?? rows.filter(row => row.managementOnly).length }} 项</span><span :class="{ 'low-stock-text': result?.lowStockCount }">低于安全库存 {{ result?.lowStockCount ?? 0 }} 项，已置顶高亮</span><span>上次完整回读：{{ stockTime(result?.lastSuccessAt) }}</span></div>
      <div class="stocked-legend"><span class="low-stock-text">红色：低库存且未请购</span><span class="requested-stock-text">橙色：低库存且已请购未到货（含尚未采购）</span><span>按近3个月的请购业务日期汇总；采购、到货数量仅统计到货少于采购的请购行。</span></div>
      <!-- 有采购分析列时保留可读列宽，横向滚动时仍可核对料号。 -->
      <el-table ref="table" v-loading="loading || refreshing" class="stocked-table" :data-pdm-column-layout="result?.cycles ? 'scroll' : undefined" :data="rows" row-key="material.id" stripe height="100%" :row-class-name="({ row }: { row: StockedMaterialRow }) => row.snapshot.isLowStock ? `is-low-stock${row.snapshot.hasPendingRequisition ? ' is-requested' : ''}` : ''" @selection-change="selected = $event">
        <el-table-column type="selection" width="38" align="center" :fixed="!!result?.cycles" />
        <el-table-column label="料号" width="108" :fixed="!!result?.cycles" show-overflow-tooltip><template #default="{ row }"><span :class="{ 'pdm-stocked-material-highlight': formalStockedMaterial(row) }">{{ row.material.materialCode }}</span></template></el-table-column>
        <el-table-column label="状态" width="60" align="center"><template #default="{ row }"><el-tag size="small" :type="formalStockedMaterial(row) ? 'success' : 'info'">{{ formalStockedMaterial(row) ? '正式' : '草稿' }}</el-tag></template></el-table-column><el-table-column label="名称" width="117" show-overflow-tooltip><template #default="{ row }"><el-tag v-if="row.managementOnly" size="small" type="info">仅常备管理</el-tag> <span>{{ row.material.name }}</span></template></el-table-column>
        <el-table-column label="图片" width="40" align="center"><template #default="{ row }"><button v-if="coverUrls[row.material.id]" class="cover-button" type="button" aria-label="预览料品图片" @click="preview = { materialId: row.material.id, initialId: row.coverImage.id }"><img :src="coverUrls[row.material.id]" alt="料品封面" /></button><span v-else>—</span></template></el-table-column>
        <el-table-column prop="material.specification" label="型号" width="98" show-overflow-tooltip /><el-table-column prop="material.brand" label="品牌" width="66" show-overflow-tooltip />
        <el-table-column label="现存量" width="60" align="right"><template #default="{ row }"><span :class="{ 'low-stock-text': row.snapshot.isLowStock }">{{ row.snapshot.stockQuantity ?? '—' }}</span></template></el-table-column>
        <el-table-column label="安全库存量" width="75" align="right"><template #default="{ row }">{{ row.snapshot.plan?.safetyStockQuantity ?? 0 }}</template></el-table-column>
        <el-table-column label="再订货量" width="75" align="right"><template #default="{ row }">{{ row.snapshot.plan?.reorderQuantity ?? 0 }}</template></el-table-column>
        <template v-if="result?.cycles">
          <el-table-column label="上次采购日期" width="100" align="center"><template #default="{ row }">{{ row.cycle?.history[0]?.date ?? '—' }}</template></el-table-column>
          <el-table-column label="上次数量" width="70" show-overflow-tooltip><template #default="{ row }">{{ row.cycle?.history[0]?.quantity ?? '—' }}</template></el-table-column>
          <el-table-column label="距今未采购" width="80"><template #default="{ row }"><span :class="{ 'cycle-overdue': row.cycle?.idle }">{{ row.cycle?.daysSince == null && row.cycle?.idle ? '长期未采购' : daysLabel(row.cycle?.daysSince) }}</span></template></el-table-column>
          <el-table-column label="上次间隔" width="70"><template #default="{ row }">{{ daysLabel(row.cycle?.lastInterval) }}</template></el-table-column>
          <el-table-column label="平均间隔" width="76"><template #default="{ row }">{{ daysLabel(row.cycle?.averageDays) }}</template></el-table-column>
          <el-table-column label="年采购次数" width="78"><template #default="{ row }">{{ row.cycle?.annualCount ?? '—' }}</template></el-table-column>
          <el-table-column label="采购周期评价" width="100"><template #default="{ row }">
            <el-tooltip v-if="row.cycle?.rating === 'insufficient'" :content="cycleInsufficientReason(row.cycle, result?.cycles)"
              :trigger="['hover', 'focus']" :show-after="180" :persistent="false" placement="top" popper-class="stock-cycle-reason-tooltip">
              <button type="button" class="cycle-link" data-rating="insufficient" @click.stop="cycleDialog?.show(row)"><span>{{ ratingLabel(row) }}</span></button>
            </el-tooltip>
            <button v-else-if="row.cycle" type="button" class="cycle-link" :data-rating="row.cycle.rating" title="查看采购明细与趋势" @click.stop="cycleDialog?.show(row)"><span>{{ ratingLabel(row) }}</span></button>
            <span v-else>—</span>
          </template></el-table-column>
          <el-table-column label="调整建议" width="116" show-overflow-tooltip><template #default="{ row }">{{ cycleAdvice(row) }}</template></el-table-column>
        </template>
        <el-table-column label="单位" width="45" align="center"><template #default="{ row }">{{ u9UnitName(row.snapshot.plan?.unitName || row.snapshot.plan?.unitCode || row.material.unitCode) }}</template></el-table-column>
        <el-table-column label="已请购" width="60" align="center"><template #default="{ row }"><span :title="row.snapshot.procurementSyncedAt ? `请购采购回读：${stockTime(row.snapshot.procurementSyncedAt)}` : ''">{{ !formalStockedMaterial(row) ? '—' : row.snapshot.hasPendingRequisition == null ? '待回读' : row.snapshot.hasPendingRequisition ? '是' : '否' }}</span></template></el-table-column>
        <el-table-column label="请购日期" width="85" align="center" show-overflow-tooltip><template #default="{ row }">{{ formalStockedMaterial(row) ? row.snapshot.requisitionDate || '—' : '—' }}</template></el-table-column>
        <el-table-column label="采购数量" width="65" align="center"><template #default="{ row }">{{ formalStockedMaterial(row) && (row.snapshot.purchaseQuantity ?? 0) > 0 ? row.snapshot.purchaseQuantity : '—' }}</template></el-table-column>
        <el-table-column label="到货数量" width="65" align="center"><template #default="{ row }">{{ formalStockedMaterial(row) && (row.snapshot.purchaseQuantity ?? 0) > 0 ? row.snapshot.arrivedQuantity : '—' }}</template></el-table-column>
        <el-table-column label="预计到货日期" width="90" align="center" show-overflow-tooltip><template #default="{ row }">{{ formalStockedMaterial(row) ? row.snapshot.expectedArrivalDate || '—' : '—' }}</template></el-table-column>
        <el-table-column label="库存提醒" width="95" align="center"><template #default="{ row }"><strong v-if="row.snapshot.isLowStock" class="low-stock-text">{{ row.snapshot.hasPendingRequisition ? '低库存·已请购' : '低于安全库存' }}</strong><span v-else>{{ row.snapshot.stockQuantity === null ? '待回读' : '—' }}</span></template></el-table-column>
        <el-table-column label="U9C同步" width="70" align="center"><template #default="{ row }"><span :title="row.snapshot.lastError || ''" :class="row.snapshot.lastError ? 'stocked-error' : 'sync-success'">{{ stockSyncLabel(row) }}</span></template></el-table-column>
        <el-table-column label="上次同步" width="150" align="center" show-overflow-tooltip><template #default="{ row }">{{ stockTime(row.snapshot.inventorySyncedAt || row.snapshot.plan?.syncedAt) }}</template></el-table-column>
      </el-table>
      <footer><span>U9C组织：{{ result?.scope.organizationCode || '—' }}</span><el-pagination v-model:current-page="page" v-model:page-size="pageSize" :total="result?.total ?? 0" :page-sizes="[20, 50, 100]" layout="total, sizes, prev, pager, next" @current-change="load(false)" @size-change="search" /></footer>
    </main>

    <el-dialog v-model="addOpen" title="从料品加入常备件" width="min(1380px, calc(100vw - 32px))" :close-on-click-modal="!adding" :show-close="!adding">
      <p v-if="addError" role="alert" class="stocked-error">{{ addError }}</p>
      <div class="stocked-add-layout">
        <section><header><strong>可选料品</strong><p>仅显示已批准且经 U9C 确认的正式料品。</p><div class="eligible-filters"><SearchField @search="searchEligible"><el-input v-model="eligibleQuery" clearable :maxlength="128" aria-label="搜索可选料品" placeholder="料号/名称/型号/品牌" @keyup.enter="searchEligible" /></SearchField><el-select v-model="eligibleBrand" clearable filterable aria-label="筛选可选料品品牌" placeholder="品牌"><el-option v-for="item in visibleEligibleBrands" :key="item" :label="item" :value="item" /></el-select></div></header>
          <el-table ref="selectionTable" v-loading="eligibleLoading" :data="eligible" row-key="id" height="100%" :empty-text="eligibleLoading ? '查询中…' : !eligibleQuery.trim() && !eligibleBrand ? '请输入料品关键词' : '未找到符合条件的正式料品'" @selection-change="updatePicked"><el-table-column type="selection" width="38" /><el-table-column prop="materialCode" label="料号" width="115" show-overflow-tooltip /><el-table-column prop="name" label="名称" min-width="115" show-overflow-tooltip /><el-table-column prop="specification" label="型号" min-width="130" show-overflow-tooltip /><el-table-column prop="brand" label="品牌" width="66" show-overflow-tooltip /></el-table>
          <el-pagination v-if="eligibleTotal > 0" class="eligible-pagination" v-model:current-page="eligiblePage" v-model:page-size="eligiblePageSize" :total="eligibleTotal" :page-sizes="[20, 50, 100]" :disabled="eligibleLoading" layout="total, sizes, prev, next" @current-change="loadEligiblePage" @size-change="searchEligible" />
        </section>
        <section><header><strong>已选料品（{{ picked.length }}）</strong></header><el-table :data="picked" height="100%" empty-text="请从左侧勾选料品"><el-table-column prop="materialCode" label="料号" width="115" show-overflow-tooltip /><el-table-column prop="name" label="名称" min-width="115" show-overflow-tooltip /><el-table-column prop="specification" label="型号" min-width="130" show-overflow-tooltip /><el-table-column label="操作" width="55"><template #default="{ row }"><el-button link type="danger" @click="unpick(row)">移除</el-button></template></el-table-column></el-table></section>
        <section><header><strong>目标标准分类（{{ targetIds.length }}）</strong><p>所选分类应用到全部已选料品；先加入常备草稿，正式生效后同步收录到标准库。</p></header><el-tree ref="addTree" :data="tree" node-key="id" show-checkbox check-strictly default-expand-all :props="{ label: 'name', children: 'children', disabled: 'disabled' }" @check="(_node: unknown, checked: { checkedKeys: string[] }) => targetIds = checked.checkedKeys" /></section>
      </div>
      <template #footer><el-button :disabled="adding" @click="addOpen = false">取消</el-button><el-button type="primary" :loading="adding" :disabled="!picked.length || !targetIds.length || picked.length > 100" @click="add">批量加入指定分类</el-button></template>
    </el-dialog>

    <el-dialog v-model="editorOpen" title="维护常备件库存规划" width="min(600px, calc(100vw - 32px))" :close-on-click-modal="!saving" :show-close="!saving">
      <p v-if="editorError" class="stocked-error" role="alert">{{ editorError }}</p>
      <el-form v-if="editing" label-width="100px" class="stocked-editor"><el-form-item label="料号"><div class="stocked-editor__readonly">{{ editing.material.materialCode }}</div></el-form-item><el-form-item label="名称"><div class="stocked-editor__readonly">{{ editing.material.name }}</div></el-form-item><el-form-item label="型号"><div class="stocked-editor__readonly">{{ editing.material.specification || '—' }}</div></el-form-item><el-form-item label="品牌"><div class="stocked-editor__readonly">{{ editing.material.brand || '—' }}</div></el-form-item><el-form-item label="U9C组织"><div class="stocked-editor__readonly">{{ result?.scope.organizationCode || '—' }}</div></el-form-item><el-form-item label="库存单位"><div class="stocked-editor__readonly">{{ u9UnitName(editing.snapshot.plan?.unitName || editing.snapshot.plan?.unitCode || editing.material.unitCode) }}</div></el-form-item><el-form-item label="安全库存量" required><el-input-number v-model="form.safetyStockQuantity" :step="1" :step-strictly="false" aria-label="安全库存量" :value-on-clear="0" :min="0" :max="999999999999" controls-position="right" /></el-form-item><el-form-item label="再订货量" required><el-input-number v-model="form.reorderQuantity" :step="1" :step-strictly="false" aria-label="再订货量" :value-on-clear="0" :min="0" :max="999999999999" controls-position="right" /></el-form-item></el-form>
      <p class="field-help">保存将库存参数和四项规划设置同步到U9C，并回查核对。安全库存量大于0时，设为再订货点法、即时规划，勾选按需求货主补货，按需求和上限/再订货量的较大量补货；设为0时，恢复MRP规划，清空规划时机和补货方法，取消勾选，并取消全局常备件标识。</p>
      <template #footer><el-button :disabled="saving" @click="editorOpen = false">取消</el-button><el-button type="primary" :loading="saving" @click="savePlan">保存并同步U9C</el-button></template>
    </el-dialog>
    <MaterialImagePreview v-if="preview" :model-value="true" :material-id="preview.materialId" :initial-id="preview.initialId" :token="token" @update:model-value="value => { if (!value) preview = null }" />
  </section>
</template>

<style scoped>
.cycle-filters { display:flex; gap:6px; align-items:center; margin-bottom:10px; flex-wrap:wrap; }
.cycle-filters button { height:28px; padding:0 12px; background:var(--pdm-surface); border:1px solid var(--pdm-container-border,var(--pdm-border)); color:var(--pdm-text); border-radius:999px; cursor:pointer; }
.cycle-filters b { margin-left:4px; font-variant-numeric:tabular-nums; }
.cycle-filters button[aria-pressed=true],.cycle-filters button:hover:enabled { color:var(--pdm-theme-accent); background:var(--pdm-theme-accent-soft); border-color:currentColor; }
.cycle-filters span,.cycle-notice { color:var(--pdm-muted); font-size:var(--pdm-font-size-caption); }
.cycle-notice { margin:0 0 8px; }
.cycle-link { cursor:pointer; height:24px; border:none; background:none; color:var(--pdm-link); text-decoration:none; }
.cycle-link span { text-decoration:underline; text-underline-offset:3px; }
:global(.stock-cycle-reason-tooltip) { max-width:min(360px,calc(100vw - 24px)); overflow-wrap:anywhere; }
.cycle-link[data-rating=normal] span { color:var(--el-color-success-dark-2); }
.cycle-link:is([data-rating=frequent],[data-rating=long]) span { color:var(--el-color-warning-dark-2); }
.cycle-link:is([data-rating=veryFrequent],[data-rating=veryLong]) span,.cycle-overdue { color:var(--el-color-danger-dark-2); }
.stocked-materials{display:grid;grid-template-columns:200px minmax(0,1fr);gap:6px;height:100%;min-height:0;font-size:var(--pdm-font-size-body)}.stocked-content{display:flex;min-width:0;min-height:0;flex-direction:column;padding:12px;overflow:hidden}.stocked-toolbar{display:flex;align-items:center;gap:8px;flex-wrap:wrap;margin-bottom:10px}.stocked-toolbar :deep(.el-button+.el-button){margin-left:0}.stocked-filters{display:flex;gap:8px;flex:1;min-width:0;flex-wrap:wrap}.stocked-filters .el-input{flex:1;min-width:120px}.stocked-filters .el-select{width:150px;flex:0 0 150px}.stocked-summary{display:flex;justify-content:space-between;gap:12px;font-size:12px;color:var(--pdm-muted);margin:0 0 10px;flex-wrap:wrap}.stocked-table{flex:1;min-height:0;width:100%;max-width:100%;min-width:0}.stocked-table :deep(.el-table__cell .cell){padding-inline:4px;box-sizing:border-box;min-width:0!important;width:100%!important;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}.stocked-table :deep(.el-table-column--selection .cell){padding-inline:0}.stocked-table :deep(.el-table__cell){font-size:11px;height:30px;padding:0;text-align:center}.stocked-table :deep(.el-table__body tr.is-low-stock){--el-table-tr-bg-color:var(--el-color-danger-light-9);--el-table-row-hover-bg-color:var(--el-color-danger-light-8)}.stocked-table :deep(tr.is-low-stock td.el-table__cell){background:var(--el-color-danger-light-9)}.stocked-legend{display:flex;flex-wrap:wrap;gap:6px 16px;margin:0 0 8px;color:var(--pdm-muted);font-size:11px;line-height:1.5}.requested-stock-text{color:var(--el-color-warning-dark-2)}.stocked-table :deep(tr.is-low-stock.is-requested td.el-table__cell){background:var(--el-color-warning-light-9)}.stocked-table :deep(tr.is-requested .low-stock-text){color:var(--el-color-warning-dark-2)}.low-stock-text{color:var(--el-color-danger);font-weight:600}.stocked-error{color:var(--el-color-danger);font-size:12px;line-height:1.6}.sync-success{color:var(--el-color-success)}.cover-button{width:26px;height:26px;border:0;padding:0;background:transparent;cursor:pointer}.cover-button img{width:26px;height:26px;object-fit:contain}.stocked-content footer{display:flex;align-items:center;justify-content:space-between;border-top:1px solid var(--pdm-border-soft);padding-top:10px;margin-top:10px;font-size:12px;color:var(--pdm-muted);gap:8px;flex-wrap:wrap}.stocked-add-layout{display:grid;grid-template-columns:minmax(0,1fr) minmax(0,1fr) 250px;gap:12px;height:min(600px,65vh)}.stocked-add-layout>section{display:flex;flex-direction:column;min-width:0;min-height:0;padding:12px;border:1px solid var(--pdm-border-soft);border-radius:6px}.stocked-add-layout header{min-height:100px}.stocked-add-layout p,.field-help{font-size:12px;line-height:1.6;color:var(--pdm-muted)}.eligible-filters{display:flex;gap:6px}.eligible-filters .el-select{flex:0 0 100px}.stocked-add-layout .el-table,.stocked-add-layout .el-tree{flex:1;min-height:0;overflow:auto}.stocked-editor .el-input-number{width:100%}.stocked-editor__readonly{box-sizing:border-box;width:100%;min-height:32px;padding:0 11px;border:1px solid var(--pdm-border-soft);border-radius:var(--el-border-radius-base);background:var(--el-fill-color-light);color:var(--pdm-muted);line-height:30px;overflow-wrap:anywhere}@media(max-width:1520px){.stocked-filters{flex-basis:100%}}@media(max-width:800px){.stocked-materials{grid-template-columns:150px minmax(0,1fr)}.stocked-filters{min-width:0;flex-wrap:wrap}.stocked-filters .el-input{flex-basis:100%}.stocked-add-layout{display:flex;flex-direction:column;overflow:auto}.stocked-add-layout>section{min-height:320px;flex-shrink:0}}@media(max-width:600px){.stocked-materials{grid-template-columns:1fr}.stocked-tree{max-height:180px}.stocked-content{min-height:500px}}
</style>
