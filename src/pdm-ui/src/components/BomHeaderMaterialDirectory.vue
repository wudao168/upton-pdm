<script setup lang="ts">
import HistoricalBomDetails from './HistoricalBomDetails.vue'
import HistoricalBomSync from './HistoricalBomSync.vue'
import BomHeaderRemovalDialog from './BomHeaderRemovalDialog.vue'
import SearchField from './SearchField.vue'
import { computed, inject, ref, watch } from 'vue'
import { listBomHeaderMaterialDirectory } from '../api'
import { pagePreferenceScopeKey } from '../pagePreference'
import { userErrorMessage } from '../userErrorMessage'
import type { BomHeaderMaterialDirectoryItem } from '../types'

const props = defineProps<{ token: string }>()
const scope = inject(pagePreferenceScopeKey, undefined)
const rows = ref<BomHeaderMaterialDirectoryItem[]>([])
const removal = ref<BomHeaderMaterialDirectoryItem>()
const loading = ref(false)
const error = ref('')
const query = ref('')
const page = ref(1)
const kindLabels: Record<string, string> = { Master: '项目主BOM', Standard: '标准件BOM', NonStandard: '非标件BOM', Electrical: '电气件BOM' }
const stateLabels: Record<string, string> = {
  NotRequested: '待发布／核对', Running: '自动处理中', ApprovalQueued: '自动审批排队中',
  WaitingRetry: '待核对／重试', Failed: '自动处理失败', Rejected: '历史申请已退回',
  Queued: '等待同步／回查', Completed: '已完成',
}
const filtered = computed(() => rows.value.filter(row => [row.projectCode, row.subprojectCode, row.projectName,
  row.materialCode, row.materialName, kindLabels[row.kind]].some(value => value.toLowerCase().includes(query.value.trim().toLowerCase()))))
const paged = computed(() => filtered.value.slice((page.value - 1) * 50, page.value * 50))
const canInspect = computed(() => rows.value.some(row => row.canInspectRemoval))
watch(query, () => { page.value = 1 })
let request = 0
async function load() {
  const current = ++request
  loading.value = true
  error.value = ''
  try {
    const result = await listBomHeaderMaterialDirectory(props.token)
    if (request !== current) return
    rows.value = result
    page.value = Math.min(page.value, Math.max(1, Math.ceil(filtered.value.length / 50)))
  } catch (reason) {
    if (request === current) error.value = reason instanceof Error ? userErrorMessage(reason.message) : 'BOM表头料号加载失败，请刷新重试。'
  } finally { if (request === current) loading.value = false }
}
watch([() => props.token, () => scope?.value], () => {
  removal.value = undefined
  rows.value = []
  if (props.token) void load()
  else { ++request; loading.value = false }
}, { immediate: true })
function openBom(row: BomHeaderMaterialDirectoryItem) {
  window.dispatchEvent(new CustomEvent('pdm-open-project', { detail: { projectId: row.projectId, tab: 'bom' } }))
}
</script>

<template>
  <section class="bom-header-directory" aria-label="BOM表头料号目录">
    <div class="bom-header-directory__toolbar">
      <SearchField><el-input v-model="query" clearable placeholder="搜索项目、料号或BOM类型" aria-label="搜索BOM表头料号" /></SearchField>
      <el-button :loading="loading" @click="load">刷新</el-button>
      <HistoricalBomDetails :token="token" @updated="load" />
      <HistoricalBomSync :token="token" @updated="load" />
    </div>
    <el-alert v-if="error" :title="error" type="error" :closable="false" show-icon />
    <el-table v-loading="loading" :data="paged" data-pdm-column-layout="scroll" stripe height="100%" empty-text="暂无BOM表头料号" class="bom-header-directory__table">
      <el-table-column prop="projectCode" label="项目号" width="100" show-overflow-tooltip />
      <el-table-column prop="subprojectCode" label="子项目号" width="100" show-overflow-tooltip />
      <el-table-column prop="projectName" label="项目名称" width="150" show-overflow-tooltip />
      <el-table-column label="BOM类型" width="100" show-overflow-tooltip><template #default="{ row }">{{ kindLabels[row.kind] || row.kind }}</template></el-table-column>
      <el-table-column prop="materialCode" label="临时／正式料号" min-width="150" show-overflow-tooltip><template #default="{ row }"><span v-stocked-material.highlight="row.materialCode">{{ row.materialCode }}</span></template></el-table-column>
      <el-table-column prop="materialName" label="料品名称" min-width="190" show-overflow-tooltip><template #default="{ row }"><span v-stocked-material="row.materialCode">{{ row.materialName }}</span></template></el-table-column>
      <el-table-column label="料号处理状态" width="100" show-overflow-tooltip><template #default="{ row }"><el-tag :type="row.automaticStatus === 'Completed' ? 'success' : ['Failed', 'Rejected'].includes(row.automaticStatus) ? 'danger' : 'info'">{{ stateLabels[row.automaticStatus] || row.automaticStatus }}</el-tag><span v-if="row.isArchived">（已停用）</span></template></el-table-column>
      <el-table-column prop="automaticMessage" label="处理说明／失败原因" min-width="240" show-overflow-tooltip />
      <el-table-column label="操作" :width="canInspect ? '172' : '150'" fixed="right">
        <template #default="{ row }">
          <div class="bom-header-directory__actions">
            <el-button link type="primary" @click="openBom(row)">查看对应BOM</el-button>
            <el-button v-if="row.canInspectRemoval" link type="danger" :disabled="loading || !!error" @click="removal = row">安全删除</el-button>
          </div>
        </template>
      </el-table-column>
    </el-table>
    <el-pagination v-model:current-page="page" :total="filtered.length" :page-size="50" layout="total, prev, pager, next" />
    <BomHeaderRemovalDialog v-if="removal" :row="removal" :kind-label="kindLabels[removal.kind]" :token="token"
      @closed="removal = undefined" @updated="load" />
  </section>
</template>

<style scoped>
.bom-header-directory{height:100%;min-width:0;min-height:0;display:flex;flex-direction:column;gap:10px;overflow:hidden}
.bom-header-directory__toolbar{display:flex;align-items:center;gap:10px;min-width:0;flex-wrap:wrap}
.bom-header-directory__toolbar p{flex:1;min-width:0;margin:0;color:var(--pdm-text-muted,var(--pdm-text-soft));font-size:12px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.bom-header-directory__toolbar .el-input{flex:0 1 260px;min-width:0}
.bom-header-directory__table{flex:1;min-height:180px;width:100%;font-size:12px}
.bom-header-directory__table :deep(.cell){white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.bom-header-directory__actions{display:flex;align-items:center;justify-content:center;gap:6px}
.bom-header-directory__actions .el-button + .el-button{margin-left:0}
.bom-header-directory :deep(.el-pagination){justify-content:flex-end}
</style>
