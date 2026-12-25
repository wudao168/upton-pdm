<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { listBom, listMaterialPage, saveOutsidePurchase } from '../api'
import { fromOutsideBom, fromOutsideMaster, outsideKinds, outsideMaterialKey, outsidePurchaseInput, outsidePurchaseProblem, outsideReasons } from '../outsidePurchase'
import type { BomItem, OutsideKind, OutsidePurchase, OutsidePurchaseItem, ReleasePackageSummary } from '../types'
import { requiresWholeQuantity, u9UnitName } from '../u9Units'
import { userErrorMessage } from '../userErrorMessage'
import SearchField from './SearchField.vue'

const props = defineProps<{
  projectId: string
  token: string
  kinds: OutsideKind[]
  pending: boolean
  allowMaster: boolean
  initialBom: Record<OutsideKind, BomItem[]>
  release: ReleasePackageSummary | null
}>()
const emit = defineEmits<{
  saved: [release: ReleasePackageSummary, submit: boolean]
  saving: [pending: boolean]
  cancel: []
}>()
const existing = props.release?.plannedOutsidePurchase
const draft = ref<OutsidePurchase>({
  reasonCode: existing?.reasonCode ?? '', detail: existing?.detail ?? '',
  costDepartment: existing?.costDepartment ?? '', createdBy: existing?.createdBy ?? '',
  items: existing?.items.map(row => ({ ...row })) ?? [],
})
const source = ref<'bom' | 'master'>('bom')
const kind = ref<OutsideKind>(props.kinds[0]!)
const search = ref('')
const term = ref('')
const results = ref<OutsidePurchaseItem[]>([])
const total = ref(0), page = ref(1), pageSize = 20
const loading = ref(false), saving = ref(false)
const searchError = ref(''), saveError = ref('')
const codes = computed(() => new Set(draft.value.items.map(outsideMaterialKey)))
const problem = computed(() => outsidePurchaseProblem(draft.value, props.kinds))
const busy = computed(() => props.pending || saving.value)
const bomCache = new Map<OutsideKind, Promise<OutsidePurchaseItem[]>>()
let controller: AbortController | undefined
let disposed = false
onBeforeUnmount(() => {
  disposed = true
  controller?.abort()
  // 权限或项目变化可能在保存请求返回之前销毁表单，立即解锁购买记录和抽屉。
  if (saving.value) emit('saving', false)
})

// 同一份编辑表单中每类 BOM 最多加载一次。保存时由服务端按原始行 ID 重核。
function bomRows(type: OutsideKind) {
  let rows = bomCache.get(type)
  if (!rows) {
    const initial = props.initialBom[type]
    rows = (initial.length ? Promise.resolve(initial) : listBom(props.projectId, type, props.token))
      .then(items => fromOutsideBom(items, type))
      .catch(error => { bomCache.delete(type); throw error })
    bomCache.set(type, rows)
  }
  return rows
}

async function lookup(next = 1) {
  controller?.abort()
  const current = new AbortController()
  controller = current
  const type = kind.value
  const query = term.value
  loading.value = true
  searchError.value = ''
  results.value = []
  total.value = 0
  page.value = next
  try {
    if (!props.kinds.includes(type)) return
    if (source.value === 'master') {
      if (!props.allowMaster || type === 'NonStandard') return
      const data = await listMaterialPage(props.token, { query, page: next, pageSize, sortBy: 'materialCode',
        sortOrder: 'asc', picker: { type: 'bomReference', kind: type } }, current.signal)
      if (current.signal.aborted) return
      results.value = fromOutsideMaster(data.items, type)
      total.value = data.total
    } else {
      const rows = await bomRows(type)
      if (current.signal.aborted) return
      const target = query.toLowerCase()
      const filtered = target ? rows.filter(row => [row.materialCode, row.materialName, row.model, row.brand]
        .some(value => value?.toLowerCase().includes(target))) : rows
      total.value = filtered.length
      results.value = filtered.slice((next - 1) * pageSize, next * pageSize)
    }
  } catch (error) {
    if (!current.signal.aborted) searchError.value = userErrorMessage(error instanceof Error ? error.message : '物料读取失败，请重试。')
  } finally {
    if (!current.signal.aborted) loading.value = false
  }
}

function find() {
  term.value = search.value.trim()
  void lookup()
}
watch([kind, source, () => props.allowMaster], () => {
  if (source.value === 'master' && (!props.allowMaster || kind.value === 'NonStandard')) {
    source.value = 'bom'
    return
  }
  find()
}, { immediate: true })

function add(row: OutsidePurchaseItem) {
  if (busy.value || codes.value.has(outsideMaterialKey(row))) return
  draft.value.items.push({ ...row })
}

async function save(submit: boolean) {
  if (busy.value || problem.value) return
  saving.value = true
  emit('saving', true)
  saveError.value = ''
  try {
    const saved = await saveOutsidePurchase(props.projectId, outsidePurchaseInput(draft.value), props.token, props.release?.id)
    if (!disposed) emit('saved', saved, submit)
  } catch (error) {
    if (!disposed) saveError.value = userErrorMessage(error instanceof Error ? error.message : '计划外购买保存失败，请核对后重试。')
  } finally {
    saving.value = false
    if (!disposed) emit('saving', false)
  }
}
</script>

<template>
  <section class="release-center pdm-panel outside-editor" aria-label="计划外购买申请">
    <header class="outside-toolbar">
      <strong>{{ release?.number || '新建计划外购买' }}</strong>
      <span class="pdm-muted">仅填写额外数量，不乘整套倍率，不计入设备 BOM，不随设备复制。</span>
      <div class="outside-actions">
        <button v-if="release" type="button" class="pdm-secondary-action" :disabled="busy" @click="emit('cancel')">取消编辑</button>
        <button type="button" class="pdm-primary-action" :disabled="busy || !!problem" @click="save(false)">保存草稿</button>
        <button type="button" class="pdm-primary-action" :disabled="busy || !!problem" @click="save(true)">提交审批</button>
      </div>
    </header>
    <div class="outside-fields">
      <label>购买原因
        <select v-model="draft.reasonCode" aria-label="购买原因" :disabled="busy" required>
          <option value="" disabled>请选择原因</option>
          <option v-for="(name, code) in outsideReasons" :key="code" :value="code">{{ name }}</option>
        </select>
      </label>
      <label>费用归属<input v-model="draft.costDepartment" :disabled="busy" maxlength="100" placeholder="部门（选填）"></label>
      <label>购买说明<input v-model="draft.detail" :disabled="busy" maxlength="500" :required="draft.reasonCode === 'other'"
        :placeholder="draft.reasonCode === 'other' ? '请填写具体原因（必填）' : '补充说明（选填）'"></label>
    </div>
    <p v-if="saveError" class="pdm-inline-error" role="alert">{{ saveError }}</p>
    <div class="outside-toolbar"><strong>购买清单 · {{ draft.items.length }} 项</strong><span class="pdm-muted" role="status">{{ problem }}</span></div>
    <div class="pdm-table-scroll outside-list">
      <table class="pdm-edit-table">
        <thead><tr><th>来源</th><th>分类</th><th>物料编码</th><th>物料名称</th><th>型号</th><th>品牌</th><th>额外数量</th><th>单位</th><th>操作</th></tr></thead>
        <tbody>
          <tr v-for="(row, index) in draft.items" :key="outsideMaterialKey(row)">
            <td>{{ row.bomItemId ? '项目 BOM' : '料品主档' }}</td><td>{{ outsideKinds[row.kind] }}</td><td>{{ row.materialCode }}</td>
            <td>{{ row.materialName }}</td><td>{{ row.model || '—' }}</td><td>{{ row.brand || '—' }}</td>
            <td><input v-quantity="requiresWholeQuantity(row.unit)" v-model.number="row.quantity" :aria-label="row.materialCode + ' 额外数量'"
              type="number" min="0.000001" step="any" :disabled="busy"></td>
            <td>{{ u9UnitName(row.unit) }}</td>
            <td><button type="button" class="pdm-danger-action" :disabled="busy" @click="draft.items.splice(index, 1)">移除</button></td>
          </tr>
          <tr v-if="!draft.items.length"><td colspan="9" class="pdm-muted">从下方选择物料，可同时添加不同分类。</td></tr>
        </tbody>
      </table>
    </div>
    <div class="outside-toolbar">
      <strong>添加物料</strong>
      <select v-model="kind" aria-label="物料分类" :disabled="busy">
        <option v-for="type in kinds" :key="type" :value="type">{{ outsideKinds[type] }}</option>
      </select>
      <select v-model="source" aria-label="物料来源" :disabled="busy">
        <option value="bom">项目 BOM</option>
        <option v-if="allowMaster && kind !== 'NonStandard'" value="master">料品主档</option>
      </select>
      <SearchField><input v-model="search" type="search" aria-label="搜索物料" maxlength="128" placeholder="料号/名称/型号/品牌" @keydown.enter.prevent="find" @search="!search && find()">
        <template #action><button type="button" class="pdm-primary-action" :disabled="busy" @click="find">搜索</button></template>
      </SearchField>
      <span v-if="kind === 'NonStandard'" class="pdm-muted">非标件须有已审核的受控图纸。</span>
      <span v-else-if="source === 'master'" class="pdm-muted">仅显示已批准的可用料品。</span>
      <div v-if="total > pageSize" class="outside-actions">
        <button type="button" class="pdm-secondary-action" :disabled="page === 1" @click="lookup(page - 1)">上一页</button>
        <span>{{ page }} / {{ Math.ceil(total / pageSize) }}</span>
        <button type="button" class="pdm-secondary-action" :disabled="page * pageSize >= total" @click="lookup(page + 1)">下一页</button>
      </div>
    </div>
    <p v-if="searchError" class="pdm-inline-error" role="alert">{{ searchError }}</p>
    <div class="pdm-table-scroll outside-results">
      <table class="pdm-edit-table">
        <thead><tr><th>物料编码</th><th>物料名称</th><th>型号</th><th>品牌</th><th>单位</th><th>操作</th></tr></thead>
        <tbody>
          <tr v-for="row in results" :key="row.bomItemId || row.materialId">
            <td>{{ row.materialCode }}</td><td>{{ row.materialName }}</td><td>{{ row.model || '—' }}</td><td>{{ row.brand || '—' }}</td>
            <td>{{ u9UnitName(row.unit) }}</td>
            <td><button type="button" class="pdm-primary-action" :disabled="busy || codes.has(outsideMaterialKey(row))"
              @click="add(row)">{{ codes.has(outsideMaterialKey(row)) ? '已添加' : '添加' }}</button></td>
          </tr>
          <tr v-if="!results.length && !searchError"><td colspan="6" class="pdm-muted">{{ loading ? '正在读取物料…' : '未找到符合条件的物料。' }}</td></tr>
        </tbody>
      </table>
    </div>
  </section>
</template>

<style scoped>
.outside-editor { overflow: auto; gap: 12px; }
.outside-toolbar, .outside-actions { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; }
.outside-actions { margin-inline-start: auto; }
.outside-fields { display: grid; grid-template-columns: 160px 190px minmax(180px, 1fr); gap: 10px; }
.outside-fields label { display: grid; min-width: 0; gap: 4px; }
.outside-fields :is(select,input) { width: 100%; }
.outside-editor :is(select,input) { min-width: 0; height: 28px; border-radius: 999px; }
.outside-editor table { min-width: 740px; width: 100%; }
.outside-editor td { white-space: normal; overflow-wrap: anywhere; }
.outside-editor td input { width: 84px; height: 24px; text-align: center; }
.outside-editor p { margin: 0; }
.outside-list { flex: 0 0 auto; max-height: 35vh; }
.outside-results { flex: 1 0 140px; }
@media (max-width: 1000px) {
  .outside-fields { grid-template-columns: 1fr; }
}
</style>
