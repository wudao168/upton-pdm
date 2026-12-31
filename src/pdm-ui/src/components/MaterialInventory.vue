<script setup lang="ts">
import { compareProjectCodesDescending } from '../projectOrder'
import { copyText } from '../copyText'
import { ElMessage } from '../statusMessage'
import type { TableColumnCtx } from 'element-plus'
import { computed, onMounted, reactive, ref, watch } from 'vue'
import { listMaterialInventory, refreshMaterialInventory } from '../api'
import type { U9InventoryRow } from '../types'
import SearchField from './SearchField.vue'
import SquareLoader from './SquareLoader.vue'

const props = withDefaults(defineProps<{
  token: string
  requestedMaterialCode?: string
  requestKey?: number
}>(), { requestedMaterialCode: '', requestKey: 0 })

const loading = ref(false)
const refreshing = ref(false)
const errorMessage = ref('')
const rows = ref<U9InventoryRow[]>([])
const warehouseOptions = ref<string[]>([])
const brandOptions = ref<string[]>([])
const projectOptions = ref<string[]>([])
const subprojectOptions = ref<Array<{ projectCode: string; subproject: string }>>([])
const total = ref(0)
const page = ref(1)
const pageSize = ref(50)
const lastSuccessfulRefreshAt = ref<string | null>(null)
const defaultFilters = {
  query: '',
  warehouse: '',
  brand: '',
  projectCode: '',
  subproject: '',
  positiveStockOnly: true,
}
const filters = reactive({ ...defaultFilters })
const appliedFilters = reactive({ ...filters, materialCode: '' })
let focusedMaterialCode = ''
let loadVersion = 0
const indexedSubprojectOptions = computed(() => {
  const projectCode = filters.projectCode.trim().toLocaleLowerCase()
  return [...new Set(subprojectOptions.value
    .filter(option => !projectCode || option.projectCode.toLocaleLowerCase() === projectCode)
    .map(option => option.subproject))]
})

async function loadInventory(resetPage = false) {
  const version = ++loadVersion
  if (resetPage) page.value = 1
  refreshing.value = false
  loading.value = true
  errorMessage.value = ''
  try {
    const result = await listMaterialInventory({
      ...appliedFilters,
      page: page.value,
      pageSize: pageSize.value,
    }, props.token)
    if (version !== loadVersion) return
    rows.value = result.items
    warehouseOptions.value = result.warehouseNames ?? []
    brandOptions.value = result.brandNames ?? []
    projectOptions.value = [...(result.projectCodes ?? [])].sort(compareProjectCodesDescending)
    subprojectOptions.value = result.subprojectOptions ?? []
    total.value = result.total
    page.value = result.page
    pageSize.value = result.pageSize
    lastSuccessfulRefreshAt.value = result.lastSuccessfulRefreshAt ?? null
  } catch (error) {
    if (version !== loadVersion) return
    errorMessage.value = error instanceof Error ? error.message : '料品库存加载失败'
    rows.value = []
    total.value = 0
  } finally {
    if (version === loadVersion) loading.value = false
  }
}

async function refreshRequestedMaterial() {
  const materialCode = props.requestedMaterialCode.trim()
  if (!materialCode) return
  const version = ++loadVersion
  loading.value = false
  focusedMaterialCode = materialCode
  filters.query = materialCode
  filters.positiveStockOnly = false
  Object.assign(appliedFilters, filters, { query: '', materialCode })
  page.value = 1
  refreshing.value = true
  errorMessage.value = ''
  try {
    const result = await refreshMaterialInventory(materialCode, props.token)
    if (version !== loadVersion) return
    rows.value = result.items
    warehouseOptions.value = result.warehouseNames ?? []
    brandOptions.value = result.brandNames ?? []
    projectOptions.value = [...(result.projectCodes ?? [])].sort(compareProjectCodesDescending)
    subprojectOptions.value = result.subprojectOptions ?? []
    total.value = result.total
    page.value = result.page
    pageSize.value = result.pageSize
    lastSuccessfulRefreshAt.value = result.lastSuccessfulRefreshAt ?? null
    ElMessage.success(`已实时刷新料号 ${materialCode} 的U9C库存`)
  } catch (error) {
    if (version !== loadVersion) return
    errorMessage.value = error instanceof Error ? error.message : 'U9C库存实时查询失败'
  } finally {
    if (version === loadVersion) refreshing.value = false
  }
}

function applyFilters() {
  const keyword = filters.query.trim()
  const exactCode = keyword.toUpperCase() === focusedMaterialCode.toUpperCase() ? focusedMaterialCode : ''
  Object.assign(appliedFilters, filters, { query: exactCode ? '' : keyword, materialCode: exactCode })
  void loadInventory(true)
}

function handleProjectChange() {
  if (filters.subproject && !indexedSubprojectOptions.value.includes(filters.subproject)) filters.subproject = ''
}

function resetFilters() {
  focusedMaterialCode = ''
  Object.assign(filters, defaultFilters)
  applyFilters()
}

function formatQuantity(value: number) {
  return Number(value || 0).toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
}

function formatTime(value?: string | null) {
  if (!value) return '—'
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '—' : date.toLocaleString('zh-CN', { hour12: false })
}

function inventorySummary({ columns, data }: { columns: TableColumnCtx<U9InventoryRow>[]; data: U9InventoryRow[] }) {
  return columns.map((column, index) => {
    if (index === 0) return '本页合计'
    if (column.property === 'stockQuantity') return formatQuantity(data.reduce((sum, row) => sum + Number(row.stockQuantity || 0), 0))
    return ''
  })
}

watch(() => props.requestKey, key => {
  if (key > 0 && props.requestedMaterialCode.trim()) void refreshRequestedMaterial()
})

onMounted(() => {
  if (props.requestKey > 0 && props.requestedMaterialCode.trim()) void refreshRequestedMaterial()
  else void loadInventory()
})
</script>

<template>
  <section class="material-inventory pdm-loading-host" aria-label="料品库存">
    <SquareLoader v-if="loading || refreshing" overlay :label="refreshing ? '正在实时查询U9C库存' : '正在加载库存快照'" />
    <div class="material-inventory__layout">
      <aside class="material-inventory__search" aria-label="库存搜索">
        <h3>库存搜索</h3>
        <div class="material-inventory__filters">
          <SearchField :disabled="refreshing" @search="applyFilters">
            <el-input v-model="filters.query" type="text" maxlength="128" clearable :disabled="refreshing"
              placeholder="名称/料号/型号/品牌" aria-label="搜索库存料品" @keyup.enter="applyFilters" />
          </SearchField>
          <el-select v-model="filters.warehouse" clearable filterable placeholder="存储地点名称" aria-label="存储地点名称">
            <el-option v-for="warehouse in warehouseOptions" :key="warehouse" :label="warehouse" :value="warehouse" />
          </el-select>
          <el-select v-model="filters.brand" clearable filterable placeholder="品牌（检索）" aria-label="库存品牌">
            <el-option v-for="brand in brandOptions" :key="brand" :label="brand" :value="brand" />
          </el-select>
          <el-select v-model="filters.projectCode" clearable filterable placeholder="项目号（检索）" aria-label="库存项目号" @change="handleProjectChange">
            <el-option v-for="projectCode in projectOptions" :key="projectCode" :label="projectCode" :value="projectCode" />
          </el-select>
          <el-select v-model="filters.subproject" clearable filterable placeholder="子项目号（检索）" aria-label="库存子项目号">
            <el-option v-for="subproject in indexedSubprojectOptions" :key="subproject" :label="subproject" :value="subproject" />
          </el-select>
        </div>
        <div class="material-inventory__actions">
          <el-checkbox v-model="filters.positiveStockOnly">仅显示现存量大于0</el-checkbox>
          <el-button :disabled="refreshing" @click="resetFilters">清空</el-button>
        </div>
      </aside>
      <div class="material-inventory__results">
        <div class="material-inventory__meta">
          <span>库存来自U9C定时全量快照</span>
          <span>最近全量刷新：{{ formatTime(lastSuccessfulRefreshAt) }}</span>
        </div>
        <el-alert v-if="errorMessage" :title="errorMessage" type="error" :closable="false" show-icon />
        <div class="material-inventory__table">
          <el-table :data="rows" height="100%" stripe show-summary :summary-method="inventorySummary" empty-text="尚无符合条件的库存记录">
            <el-table-column align="center" prop="warehouseName" label="存储地点名称" min-width="150" show-overflow-tooltip />
            <el-table-column align="center" prop="materialCode" label="料号" min-width="130" show-overflow-tooltip>
              <template #default="{ row }">
                <button v-if="row.materialCode" type="button" class="pdm-text-action" v-stocked-material.highlight="row.materialCode"
                  :aria-label="`复制料号 ${row.materialCode}`" title="点击复制料号" @click.stop="copyText(row.materialCode, '料号')">{{ row.materialCode }}</button>
                <span v-else>—</span>
              </template>
            </el-table-column>
            <el-table-column align="center" prop="itemName" label="品名" min-width="150" show-overflow-tooltip ><template #default="{ row }"><span v-stocked-material="row.materialCode">{{ row.itemName }}</span></template></el-table-column>
            <el-table-column align="center" label="品牌" min-width="110" show-overflow-tooltip><template #default="{ row }">{{ row.brand || '—' }}</template></el-table-column>
            <el-table-column align="center" label="规格" min-width="190" show-overflow-tooltip>
              <template #default="{ row }">
                <button v-if="row.specification" type="button" class="pdm-text-action"
                  :aria-label="`复制规格 ${row.specification}`" title="点击复制规格" @click.stop="copyText(row.specification, '规格')">{{ row.specification }}</button>
                <span v-else>—</span>
              </template>
            </el-table-column>
            <el-table-column align="center" label="项目号" min-width="120" show-overflow-tooltip><template #default="{ row }">{{ row.projectCode || '—' }}</template></el-table-column>
            <el-table-column align="center" label="项目名称" min-width="150" show-overflow-tooltip><template #default="{ row }">{{ row.projectName || '—' }}</template></el-table-column>
            <el-table-column align="center" label="子项目" min-width="110" show-overflow-tooltip><template #default="{ row }">{{ row.subproject || '—' }}</template></el-table-column>
            <el-table-column align="center" prop="stockQuantity" label="现存量（库存单位）" min-width="145"><template #default="{ row }">{{ formatQuantity(row.stockQuantity) }}</template></el-table-column>
            <el-table-column align="center" prop="refreshedAt" label="最近刷新时间" min-width="165"><template #default="{ row }">{{ formatTime(row.refreshedAt) }}</template></el-table-column>
          </el-table>
        </div>
        <el-pagination v-model:current-page="page" v-model:page-size="pageSize" :page-sizes="[50, 100, 200]" :total="total" layout="total, sizes, prev, pager, next" @current-change="loadInventory()" @size-change="loadInventory(true)" />
      </div>
    </div>
  </section>
</template>

<style scoped>
.material-inventory{height:100%;min-height:0;padding:4px 0}.material-inventory__layout{height:100%;min-height:0;display:grid;grid-template-columns:200px minmax(0,1fr);gap:12px}.material-inventory__search{box-sizing:border-box;width:200px;min-height:0;padding:16px;border:1px solid var(--pdm-border);border-radius:8px;background:var(--pdm-table-header)}.material-inventory__search h3{margin:0 0 14px;font-size:14px;color:var(--pdm-text)}.material-inventory__filters{display:grid;grid-template-columns:1fr;gap:10px}.material-inventory__actions{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:10px;margin-top:14px}.material-inventory__actions :deep(.el-checkbox){grid-column:1/-1}.material-inventory__actions :deep(.el-button){width:100%;margin-left:0}.material-inventory__results{min-width:0;min-height:0;display:flex;flex-direction:column;gap:12px}.material-inventory__meta{display:flex;justify-content:space-between;gap:16px;color:var(--pdm-muted);font-size:12px}.material-inventory__table{min-height:0;flex:1 1 auto}@media(max-width:900px){.material-inventory{overflow:auto}.material-inventory__layout{height:auto;grid-template-columns:minmax(0,1fr)}.material-inventory__search{width:auto}.material-inventory__meta{flex-direction:column;gap:4px}.material-inventory__table{height:560px}}
</style>

<style scoped>
.material-inventory__search { overflow-y: auto; }
.material-inventory__filters :deep(.pdm-search-field) { width: 100%; min-width: 0; }
</style>
