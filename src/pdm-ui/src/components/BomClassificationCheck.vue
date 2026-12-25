<script setup lang="ts">
import { computed, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { ElPagination } from 'element-plus'
import { requestJson } from '../api'
import { userErrorMessage } from '../userErrorMessage'
import SearchField from './SearchField.vue'

interface AssemblyRoot {
  documentId: string
  fileName: string
  classification?: string | null
}
interface CheckItem {
  status: string
  reason: string
  instancePath: string
  fileName: string
  drawingNumber?: string | null
  classification?: string | null
  sourceQuantity?: number | null
  effectiveQuantity?: number | null
}
interface ClassificationReport {
  snapshotId: string | null
  roots: AssemblyRoot[]
  items: CheckItem[]
}

const props = defineProps<{ projectId: string; rootDocumentId?: string; token: string; pending: boolean }>()
const open = ref(false)
const loading = ref(false)
const failure = ref('')
const report = shallowRef<ClassificationReport>()
const keyword = ref('')
const status = ref('')
const page = ref(1)
const pageSize = 50
const scroll = ref<HTMLElement>()
const statuses = computed(() => {
  const counts = new Map<string, number>()
  for (const item of report.value?.items ?? []) counts.set(item.status, (counts.get(item.status) ?? 0) + 1)
  return counts
})
const filtered = computed(() => {
  const query = keyword.value.trim().toLowerCase()
  return (report.value?.items ?? []).filter(item => (!status.value || item.status === status.value)
    && (!query || [item.fileName, item.drawingNumber, item.instancePath, item.reason, item.classification]
      .some(field => field?.toLowerCase().includes(query))))
})
const rows = computed(() => filtered.value.slice((page.value - 1) * pageSize, page.value * pageSize))
watch([keyword, status, report], () => { page.value = 1 })
watch(rows, () => { if (scroll.value) scroll.value.scrollTop = 0 })

// Changing project or company invalidates the report.
let generation = 0
function reset() {
  generation++
  report.value = undefined
  failure.value = keyword.value = status.value = ''
  open.value = loading.value = false
}
watch([() => props.projectId, () => props.rootDocumentId, () => props.token], reset)
onBeforeUnmount(reset)
async function load() {
  if (loading.value) return
  const request = ++generation
  open.value = true
  loading.value = true
  failure.value = ''
  report.value = undefined
  try {
    const scope = props.rootDocumentId ? `?rootDocumentId=${encodeURIComponent(props.rootDocumentId)}` : ''
    const data = await requestJson<ClassificationReport>(`/api/projects/${props.projectId}/bom-classification-check${scope}`, {}, props.token)
    if (request !== generation) return
    if (!Array.isArray(data?.roots) || !Array.isArray(data.items)) throw new Error('未能读取完整的分类检查结果，请刷新后重试。')
    report.value = data
    if (!statuses.value.has(status.value)) status.value = ''
  } catch (error) {
    if (request === generation) failure.value = error instanceof Error
      ? userErrorMessage(error.message) : '分类检查未完成，请重新读取。'
  } finally {
    if (request === generation) loading.value = false
  }
}
</script>

<template>
  <button class="pdm-secondary-action pdm-bom-classification-trigger" type="button" :disabled="pending" @click="load">分类异常检查</button>
  <el-drawer v-model="open" title="分类异常检查" size="min(1120px, 96vw)" append-to-body destroy-on-close
    @close="reset">
    <template #footer>
      <button v-if="report" class="pdm-secondary-action" type="button" @click="load">刷新</button>
    </template>
    <section class="classification-check" aria-label="项目分类检查结果" :aria-busy="loading">
      <div v-if="loading" role="status">正在核对项目装配结构和来源数量…</div>
      <div v-else-if="failure" class="check-toolbar" role="alert">
        <span>{{ failure }}</span>
        <button type="button" class="pdm-secondary-action" @click="load">重新读取</button>
      </div>
      <p v-else-if="report && !report.snapshotId" class="check-note">当前项目尚无可核对的存档结构，请先存档后再检查。</p>
      <template v-else-if="report">
        <header class="check-toolbar">
          <h3>{{ rootDocumentId ? '所选总装' : '项目总装' }}</h3>
          <span class="check-note">仅部件图展开下级，标准件、非标件整件计量，虚拟件整支不计量。</span>
        </header>
        <div v-if="report.roots.length" class="root-list">
          <div v-for="root in report.roots" :key="root.documentId" class="root-row">
            <strong>{{ root.fileName }}</strong>
            <span>{{ root.classification || '待分类' }}</span>
          </div>
        </div>
        <p v-else class="check-note">当前项目没有独立总装。</p>
        <div class="check-toolbar">
          <h3>异常与排除明细</h3>
          <select v-model="status" aria-label="筛选分类检查状态">
            <option value="">全部状态（{{ report.items.length }}）</option>
            <option v-for="[label, count] in statuses" :key="label" :value="label">{{ label }}（{{ count }}）</option>
          </select>
          <SearchField><input v-model="keyword" type="search" aria-label="搜索分类检查明细" placeholder="料号、文件名、路径或原因"></SearchField>
        </div>
        <div ref="scroll" class="check-scroll">
          <table class="pdm-edit-table" aria-label="分类异常及排除明细" data-pdm-min-width data-pdm-column-layout="custom">
            <thead><tr><th>状态</th><th>文件名称</th><th>物料编码</th><th>物料分类</th><th>源数量</th><th>有效数量</th><th>原因及实例路径</th></tr></thead>
            <tbody>
              <tr v-for="(item, index) in rows" :key="index">
                <td>{{ item.status }}</td><td>{{ item.fileName || '—' }}</td><td>{{ item.drawingNumber || '—' }}</td>
                <td>{{ item.classification || '待分类' }}</td><td>{{ item.sourceQuantity ?? '—' }}</td><td>{{ item.effectiveQuantity ?? '—' }}</td>
                <td>{{ item.reason }}<span v-if="item.instancePath" class="check-note">{{ item.instancePath }}</span></td>
              </tr>
              <tr v-if="!rows.length"><td colspan="7" class="pdm-empty-info">{{ report.items.length ? '没有符合筛选条件的记录。' : '当前项目没有分类异常或排除记录。' }}</td></tr>
            </tbody>
          </table>
        </div>
        <ElPagination v-if="filtered.length > pageSize" v-model:current-page="page" :page-size="pageSize"
          :total="filtered.length" layout="total, prev, pager, next" :pager-count="5" />
      </template>
    </section>
  </el-drawer>
</template>

<style scoped>
.classification-check { display: flex; flex-direction: column; gap: 12px; height: 100%; color: var(--pdm-text); font-size: var(--pdm-font-size-body); }
.check-toolbar, .root-row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.check-toolbar h3 { margin: 0; font-size: var(--pdm-font-size-heading); }
.check-toolbar .check-note, .root-row strong { flex: 1 1 210px; }
.check-note { display: block; margin: 0; font-size: var(--pdm-font-size-caption); color: var(--pdm-muted); }
.root-list { max-height: 26%; overflow: auto; flex-shrink: 0; }
.root-row { padding: 6px 0; border-bottom: 1px solid var(--pdm-border); overflow-wrap: anywhere; }
.check-toolbar select { max-width: 100%; height: 28px; border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 999px; background: var(--pdm-surface); color: inherit; padding-inline: 8px; }
.check-toolbar .pdm-search-field { width: min(300px, 100%); }
.check-scroll { overflow: auto; min-height: 140px; }
.check-scroll table { width: 100%; min-width: 690px; table-layout: fixed; font-size: var(--pdm-font-size-body); }
.check-scroll th { position: sticky; top: 0; background: var(--pdm-table-header); font-size: var(--pdm-font-size-heading); }
.check-scroll th:nth-child(2) { width: 18%; }
.check-scroll th:nth-child(5), .check-scroll th:nth-child(6) { width: 68px; }
.check-scroll th:last-child { width: 30%; }
.check-scroll td { white-space: normal; overflow-wrap: anywhere; height: auto; padding: 8px; text-align: center; vertical-align: middle; }
.check-scroll td:nth-child(2) { text-align: left; }
.check-scroll td .check-note { margin-top: 4px; }
</style>
