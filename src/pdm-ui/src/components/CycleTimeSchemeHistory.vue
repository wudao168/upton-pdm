<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { ElMessageBox } from 'element-plus'
import {
  batchEditCycleTimeSchemes, deleteCycleTimeScheme, listCycleTimeSchemes,
  type CycleTimeSchemePatch, type CycleTimeSchemeSummary,
} from '../designTools/cycleTimeHistory'
import { formatSeconds } from '../designTools/cycleTimeScheme'
import { ElMessage } from '../statusMessage'
import { userErrorMessage } from '../userErrorMessage'
import CycleTimeSchemeBatchDialog from './CycleTimeSchemeBatchDialog.vue'
import SearchField from './SearchField.vue'

const props = defineProps<{ token: string; active: boolean; revision: number; canEdit: boolean; canDelete: boolean }>()
const emit = defineEmits<{ open: [id: string] }>()

const searchText = ref('')
const query = ref('')
const customerText = ref('')
const customerQuery = ref('')
const page = ref(1)
const pageSizes = [20, 50, 100]
const pageSize = ref(pageSizes[0])
const refresh = ref(0)
const rows = ref<CycleTimeSchemeSummary[]>([])
const total = ref(0)
const pending = ref(false)
const error = ref('')
const selectedIds = ref(new Set<string>())
const editableRows = computed(() => props.canEdit ? rows.value.filter(row => row.canUpdate === true) : [])
const selectedRows = computed(() => editableRows.value.filter(row => selectedIds.value.has(row.id)))
const allSelected = computed(() => editableRows.value.length > 0 && selectedRows.value.length === editableRows.value.length)
const batchOpen = ref(false)
const mutating = ref(false)
let mutationRequest: AbortController | undefined
const savedTime = new Intl.DateTimeFormat('zh-CN', { dateStyle: 'short', timeStyle: 'medium', hour12: false })

function search() {
  if (mutating.value) return
  const value = searchText.value.trim()
  const customer = customerText.value.trim()
  if (value === query.value && customer === customerQuery.value && page.value === 1) refresh.value++
  else {
    query.value = value
    customerQuery.value = customer
    page.value = 1
  }
}

function changePageSize(value: number) {
  pageSize.value = value
  page.value = 1
}

function setPageSelection(checked: boolean) {
  selectedIds.value = new Set(checked ? editableRows.value.map(row => row.id) : [])
}

function setRowSelection(id: string, checked: boolean) {
  if (checked) selectedIds.value.add(id)
  else selectedIds.value.delete(id)
}

function rowName(row: CycleTimeSchemeSummary) {
  return [row.projectNumber, row.projectName, row.productName].filter(Boolean).join(' · ') || '未命名方案'
}

function showRequiredCycleTime(value: number | string | null | undefined) {
  if (value == null || value === '') return '—'
  const seconds = Number(value)
  return Number.isFinite(seconds) ? `${formatSeconds(seconds)} s` : '—'
}

function showSavedTime(value: string) {
  const time = Date.parse(value)
  return Number.isFinite(time) ? savedTime.format(time) : '—'
}

function resetPage() {
  rows.value = []
  total.value = 0
  error.value = ''
  page.value = 1
  batchOpen.value = false
  mutationRequest?.abort()
}

async function runMutation(operation: (signal: AbortSignal) => Promise<void>, fallback: string) {
  if (mutating.value || !props.active) return
  const request = new AbortController()
  mutationRequest = request
  mutating.value = true
  try {
    await operation(request.signal)
  } catch (reason) {
    if (!request.signal.aborted) ElMessage.error(reason instanceof Error ? userErrorMessage(reason.message) : fallback)
  } finally {
    mutationRequest = undefined
    mutating.value = false
  }
}

function saveBatch(changes: CycleTimeSchemePatch) {
  const items = selectedRows.value.map(({ id, savedAt }) => ({ id, expectedSavedAt: savedAt }))
  if (!items.length) return
  return runMutation(async (signal) => {
    const result = await batchEditCycleTimeSchemes(props.token, items, changes, signal)
    if (signal.aborted) return
    batchOpen.value = false
    refresh.value++
    ElMessage.success(`已批量保存 ${result.updated} 条节拍方案。`, { scope: 'page' })
  }, '批量编辑失败，请重试。')
}

function removeScheme(row: CycleTimeSchemeSummary) {
  if (!props.canDelete) return
  return runMutation(async (signal) => {
    try {
      await ElMessageBox.confirm(
        `确认删除「${rowName(row)}」吗？保存时间为 ${showSavedTime(row.savedAt)}。删除后无法恢复。`,
        '删除节拍方案',
        { type: 'warning', confirmButtonText: '确认删除', cancelButtonText: '取消', confirmButtonClass: 'pdm-danger-confirm' },
      )
    } catch {
      return
    }
    if (signal.aborted || !props.canDelete || !props.active) return
    await deleteCycleTimeScheme(props.token, row.id, row.savedAt, signal)
    if (signal.aborted) return
    refresh.value++
    ElMessage.success('已删除节拍方案。', { scope: 'page' })
  }, '删除节拍方案失败，请重试。')
}

watch(() => props.token, resetPage, { flush: 'sync' })
watch(() => props.canEdit, (allowed) => {
  if (allowed) return
  setPageSelection(false)
  batchOpen.value = false
})
watch(
  [() => props.active, () => props.token, () => props.revision, query, customerQuery, page, pageSize, refresh],
  async ([active, token, , search, customer, currentPage, size], _, onCleanup) => {
    setPageSelection(false)
    batchOpen.value = false
    if (!active || !token) {
      pending.value = false
      return
    }
    const request = new AbortController()
    onCleanup(() => request.abort())
    pending.value = true
    error.value = ''
    rows.value = []
    try {
      const result = await listCycleTimeSchemes(token, search, currentPage, size, request.signal, customer)
      if (request.signal.aborted) return
      total.value = result.total
      const lastPage = Math.max(1, Math.ceil(result.total / size))
      if (currentPage > lastPage) page.value = lastPage
      else rows.value = result.items
    } catch (reason) {
      if (!request.signal.aborted) {
        error.value = reason instanceof Error ? userErrorMessage(reason.message) : '读取节拍方案失败，请重试。'
      }
    } finally {
      if (!request.signal.aborted) pending.value = false
    }
  },
  { immediate: true },
)
onBeforeUnmount(() => mutationRequest?.abort())
</script>

<template>
  <section class="cycle-history" aria-label="节拍方案查询">
    <div class="cycle-history__toolbar">
      <slot name="toolbar-start" />
      <el-input
        v-model="customerText"
        class="cycle-history__customer"
        aria-label="按客户名称筛选"
        placeholder="客户名称"
        maxlength="160"
        :disabled="mutating"
        clearable
        @clear="search"
        @keydown.enter.prevent="search"
      />
      <SearchField class="cycle-history__search" @search="search">
        <input
          v-model="searchText"
          type="search"
          maxlength="160"
          aria-label="搜索节拍方案"
          placeholder="项目号、项目名称、客户或产品"
          :disabled="mutating"
          @keydown.enter.prevent="search"
        >
      </SearchField>
      <button
        v-if="canEdit"
        type="button"
        class="pdm-secondary-action"
        :disabled="pending || mutating || !selectedRows.length"
        @click="batchOpen = true"
      >批量编辑</button>
      <span v-if="selectedRows.length" class="cycle-history__selection" role="status">本页已选 {{ selectedRows.length }} 条</span>
    </div>

    <div v-if="error" class="cycle-history__error" role="alert">
      <span>{{ error }}</span>
      <button type="button" class="pdm-secondary-action" :disabled="mutating" @click="refresh++">重试</button>
    </div>
    <div class="cycle-history__scroll">
      <table class="pdm-fit-columns cycle-history__table" data-pdm-min-width="900" aria-label="已保存的节拍方案" :aria-busy="pending || mutating">
        <colgroup><col v-if="canEdit" class="cycle-history__check"><col class="cycle-history__number"><col><col><col><col class="cycle-history__cycle"><col class="cycle-history__person"><col class="cycle-history__time"><col class="cycle-history__action"></colgroup>
        <thead>
          <tr>
            <th v-if="canEdit" scope="col">
              <el-checkbox
                :model-value="allSelected"
                :indeterminate="selectedRows.length > 0 && !allSelected"
                :disabled="pending || mutating || !editableRows.length"
                aria-label="选择本页可编辑方案"
                @change="setPageSelection($event === true)"
              />
            </th>
            <th scope="col">项目号</th>
            <th scope="col">项目名称</th>
            <th scope="col">客户名称</th>
            <th scope="col">产品名称</th>
            <th scope="col">要求节拍</th>
            <th scope="col">方案人员</th>
            <th scope="col">保存时间</th>
            <th scope="col">操作</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="row in rows" :key="row.id">
            <td v-if="canEdit">
              <el-checkbox
                :model-value="selectedIds.has(row.id)"
                :disabled="mutating || row.canUpdate !== true"
                :aria-label="`选择方案 ${rowName(row)}，保存于 ${showSavedTime(row.savedAt)}`"
                :title="row.canUpdate === true ? undefined : '只有原保存人可编辑此方案'"
                @change="setRowSelection(row.id, $event === true)"
              />
            </td>
            <td :title="row.projectNumber">{{ row.projectNumber || '—' }}</td>
            <td :title="row.projectName">{{ row.projectName || '—' }}</td>
            <td :title="row.customer">{{ row.customer || '—' }}</td>
            <td :title="row.productName">{{ row.productName || '—' }}</td>
            <td>{{ showRequiredCycleTime(row.requiredCycleTime) }}</td>
            <td :title="row.author">{{ row.author || '姓名待补充' }}</td>
            <td><time :datetime="row.savedAt">{{ showSavedTime(row.savedAt) }}</time></td>
            <td>
              <div class="cycle-history__actions">
                <button type="button" class="pdm-text-action" :disabled="mutating" @click="emit('open', row.id)">打开</button>
                <button v-if="canDelete" type="button" class="pdm-text-action pdm-danger-action" :disabled="mutating" @click="removeScheme(row)">删除</button>
              </div>
            </td>
          </tr>
          <tr v-if="pending || (!rows.length && !error)">
            <td class="cycle-history__empty" :colspan="canEdit ? 9 : 8" role="status">
              {{ pending ? '正在查询…' : query || customerQuery ? '没有符合条件的节拍方案。' : '暂无已保存的节拍方案。' }}
            </td>
          </tr>
        </tbody>
      </table>
    </div>
    <el-pagination
      v-show="!error"
      v-model:current-page="page"
      class="cycle-history__pagination"
      aria-label="节拍方案分页"
      :total="total"
      :page-size="pageSize"
      :page-sizes="pageSizes"
      :disabled="pending || mutating"
      layout="total, sizes, prev, pager, next"
      @update:page-size="changePageSize"
    />
    <CycleTimeSchemeBatchDialog v-if="canEdit" v-model="batchOpen" :count="selectedRows.length" :saving="mutating" @submit="saveBatch" />
  </section>
</template>

<style scoped>
.cycle-history { display:flex; flex:1; flex-direction:column; gap:10px; min-width:0; min-height:0; width:100%; padding-block:10px; }
.cycle-history__toolbar { display:flex; flex-wrap:wrap; align-items:center; gap:8px; }
.cycle-history__customer { width:min(200px,100%); }
.cycle-history__search { width:min(280px,100%); }
.cycle-history__selection { color:var(--pdm-muted); }
.cycle-history__error { display:flex; align-items:center; flex-wrap:wrap; gap:8px; color:var(--pdm-danger); }
.cycle-history__scroll { min-width:0; overflow:auto; border:1px solid var(--pdm-container-border,var(--pdm-border)); }
.cycle-history__table { width:100%; min-width:900px; table-layout:fixed; border-collapse:collapse; }
.cycle-history__table :is(th,td) { text-align:center; vertical-align:middle; padding:6px 8px; white-space:nowrap; border-bottom:1px solid var(--pdm-border); }
.cycle-history__table th { position:sticky; top:0; background:var(--pdm-table-header); }
.cycle-history__table tr:last-child td { border-bottom:0; }
.cycle-history__table tr:hover td { background:var(--pdm-surface-muted); }
.cycle-history__table .cycle-history__check { width:40px; }
.cycle-history__table :is(th,td):has(> .el-checkbox) { padding-block:0; }
.cycle-history__table :deep(.el-checkbox) { height:29px; margin:0; }
.cycle-history__table .cycle-history__number { width:120px; }
.cycle-history__table .cycle-history__cycle { width:90px; }
.cycle-history__table .cycle-history__person { width:100px; }
.cycle-history__table .cycle-history__time { width:155px; }
.cycle-history__table .cycle-history__action { width:100px; }
.cycle-history__actions { display:flex; justify-content:center; align-items:center; gap:4px; }
.cycle-history__table .cycle-history__empty { padding:20px 8px; color:var(--pdm-muted); }
.cycle-history__pagination { max-width:100%; flex-wrap:wrap; }
</style>
