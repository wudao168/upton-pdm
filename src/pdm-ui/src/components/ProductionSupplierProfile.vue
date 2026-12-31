<script setup lang="ts">
import { computed, ref, shallowRef, watch } from 'vue'
import { u9UnitName } from '../u9Units'
import { productionEventTime } from '../productionTracking'
import type { SupplyOnTimeRate, SupplyTraceTarget } from '../productionSupply'
import { readSupplierRecords, type ProductionSupplier, type SupplierQualityResult, type SupplierRecordsPage,
  type SupplierRecordsView } from '../productionSuppliers'
import PersonName from './PersonName.vue'
import SearchField from './SearchField.vue'
import SupplyDetailTable from './SupplyDetailTable.vue'
import ProductionSupplyTrace from './ProductionSupplyTrace.vue'
import ProductionSupply from './ProductionSupply.vue'

const props = defineProps<{ token: string; username: string; supplier?: ProductionSupplier; categories: string; canManage: boolean }>()
const emit = defineEmits<{ back: []; edit: [] }>()
const tabs = [['profile', '供应商资料'], ['owners', '分管人员'], ['delivery', '交付记录'], ['quality', '质检记录']] as const
const tab = ref<'profile' | 'owners' | SupplierRecordsView>(props.supplier ? 'profile' : 'delivery')
const mode = computed(() => tab.value === 'delivery' || tab.value === 'quality' ? tab.value : undefined)
const search = ref(''), applied = ref(''), page = ref(1), revision = ref(0)
const result = shallowRef<SupplierRecordsPage>()
const loading = ref(false), error = ref('')
const trace = shallowRef<SupplyTraceTarget>()
const follow = shallowRef<{ project: string; target: SupplyTraceTarget }>()
const fields = computed(() => {
  const supplier = props.supplier
  return supplier ? [
    ['供应商编码', supplier.code], ['简称', supplier.name], ['全称', supplier.fullName], ['供应商分类', props.categories],
    ['联系人', supplier.contact], ['联系人电话', supplier.contactPhone], ['公司电话', supplier.phone],
    ['公司地址', supplier.address], ['备注', supplier.remarks], ['状态', supplier.isActive ? '启用' : '停用'],
  ] : []
})
const columnStart = ['项目／发布包', '图号／版次', '原外协批次', '当前环节']
const deliveryColumns = [...columnStart, '首交／首收', '原／最新承诺', '首轮全量到货', '操作']
const qualityColumns = [...columnStart, '首检', '复检', '来源待核对', '返工轮次', '最近检验', '操作']
const rate = (onTime?: SupplyOnTimeRate) => onTime?.sample
  ? `${(onTime.onTime * 100 / onTime.sample).toFixed(1)}%（${onTime.onTime}/${onTime.sample} 批）` : '暂无有效样本'
const inspection = (value: SupplierQualityResult) => [
  [value.ordinaryPass, '普通合格'], [value.conceded, '让步'], [value.rework, '返工'],
  [value.returned, '退货'], [value.scrap, '报废'],
].filter(([quantity]) => quantity).map(([quantity, name]) => `${name} ${quantity}`).join(' · ') || '—'

watch(() => [props.token, props.supplier?.id, mode.value, applied.value, page.value, revision.value] as const,
  async ([token, id, view, filter, current], _, cleanup) => {
    result.value = undefined
    loading.value = false
    error.value = ''
    if (!token || !view) return
    const request = new AbortController()
    cleanup(() => request.abort())
    loading.value = true
    try {
      const rows = await readSupplierRecords(token, id ?? '', view, filter, current, request.signal)
      if (!request.signal.aborted) result.value = rows
    } catch {
      if (!request.signal.aborted) error.value = '暂时无法读取供应商记录，请检查网络或刷新重试。'
    } finally {
      if (!request.signal.aborted) loading.value = false
    }
  }, { immediate: true })

function choose(value: typeof tab.value) {
  if (value === tab.value) return
  tab.value = value
  search.value = ''
  applied.value = ''
  page.value = 1
}
function applySearch() { page.value = 1; applied.value = search.value.trim() }
function openFollow(project: string, target: SupplyTraceTarget) { follow.value = { project, target } }
</script>

<template>
  <ProductionSupply v-if="follow" :key="follow.target.lotId" :token="token" :username="username" active
    :initial-project="follow.project" :initial-batch="follow.target" :can-follow="false" :can-assign="false"
    :return-label="trace ? '返回批次追溯' : '返回交付记录'" @return-trace="follow = undefined" />
  <ProductionSupplyTrace v-else-if="trace" :token="token" active :target="trace" @back="trace = undefined" @follow="openFollow" />
  <section v-else class="supplier-profile" aria-label="供应商详情">
    <header class="supplier-profile__header">
      <button type="button" class="pdm-secondary-action" @click="emit('back')">返回供应商库</button>
      <div>
        <h2>{{ supplier ? `${supplier.code} · ${supplier.name}` : '关联待核对' }}</h2>
        <p v-if="supplier">{{ supplier.fullName }} · {{ categories || '未分类' }}</p>
        <p v-else>查看缺少有效供应商 ID 的非标外协记录。</p>
      </div>
      <button v-if="canManage && supplier" class="pdm-secondary-action" type="button" @click="emit('edit')">维护供应商</button>
    </header>
    <nav class="pdm-tabs" aria-label="供应商详情页签">
      <template v-for="[key, name] in tabs" :key="key">
        <button v-if="supplier || key === 'delivery' || key === 'quality'" type="button" :aria-current="tab === key ? 'page' : undefined"
          @click="choose(key)">{{ name }}</button>
      </template>
    </nav>
    <dl v-if="tab === 'profile'" class="supplier-profile__fields">
      <div v-for="[label, value] in fields" :key="label"><dt>{{ label }}</dt><dd>{{ value || '—' }}</dd></div>
    </dl>
    <template v-else-if="tab === 'owners' && supplier">
      <dl class="supplier-profile__fields">
        <div><dt>主分管</dt><dd><PersonName v-if="supplier.owner" :name="supplier.ownerName || '姓名待补充'" /><span v-else>未分管</span></dd></div>
        <div><dt>协同人员</dt><dd>{{ supplier.collaborators?.map(person => person.displayName).join('、') || '—' }}</dd></div>
      </dl>
      <h3>分管交接记录</h3>
      <SupplyDetailTable :columns="['时间', '主分管变更', '协同人员变更', '记录人']" :empty="!supplier.ownerChanges?.length" :min-width="620">
        <tr v-for="(entry, index) in (supplier.ownerChanges ?? []).slice().reverse()" :key="index">
          <td>{{ productionEventTime(entry.changedAt) }}</td><td>{{ entry.previousOwner || '未分管' }} → {{ entry.owner || '未分管' }}</td>
          <td>{{ entry.previousCollaborators.join('、') || '—' }} → {{ entry.collaborators.join('、') || '—' }}</td>
          <td><PersonName :name="entry.actorName" /></td>
        </tr>
      </SupplyDetailTable>
    </template>
    <template v-else-if="mode">
      <form class="pdm-toolbar supplier-profile__filters" @submit.prevent="applySearch">
        <SearchField><input v-model="search" type="search" aria-label="搜索供应商批次" placeholder="项目/图号/批次"></SearchField>
        <button type="submit" class="pdm-secondary-action" :disabled="loading">搜索</button>
        <button type="button" class="pdm-secondary-action" :disabled="loading" @click="revision++">刷新</button>
      </form>
      <p v-if="loading" role="status">正在读取供应商批次…</p>
      <p v-else-if="error" role="alert">{{ error }}</p>
      <p v-else-if="result && !result.canRead" class="pdm-empty-info">暂无可查看的项目记录，请核对项目查看权限。</p>
      <template v-else-if="result">
        <dl v-if="mode === 'delivery'" class="supplier-profile__fields supplier-profile__metrics">
          <div><dt>待交含重交</dt><dd>{{ result.pending }} 批</dd></div>
          <div><dt>当前延期</dt><dd>{{ result.overdue }} 批</dd></div>
          <div><dt>原承诺兑现率</dt><dd>{{ rate(result.originalOnTime) }}</dd></div>
          <div><dt>最新承诺兑现率</dt><dd>{{ rate(result.latestOnTime) }}</dd></div>
        </dl>
        <dl v-else-if="result.firstPass.length" class="supplier-profile__fields supplier-profile__metrics">
          <div v-for="group in result.firstPass" :key="group.unit">
            <dt>首检普通合格率（{{ u9UnitName(group.unit) }}）</dt>
            <dd>{{ (group.pass * 100 / group.inspected).toFixed(1) }}%（{{ group.pass }}/{{ group.inspected }}）</dd>
          </div>
        </dl>
        <SupplyDetailTable :label="mode === 'delivery' ? '供应商交付批次' : '供应商质检批次'"
          :columns="mode === 'delivery' ? deliveryColumns : qualityColumns" :empty="!result.rows.length" :min-width="840">
          <tr v-for="row in result.rows" :key="row.lotId">
            <td>{{ row.project }}<small>{{ row.package }}</small></td>
            <td>{{ row.drawing }} {{ row.revision }}<small>{{ row.name }}</small></td><td :title="row.lotId">{{ row.lotId.slice(0, 8) }}
              <small v-if="!supplier">{{ row.supplier }}</small></td>
            <td>{{ row.stage }}<small v-if="row.delivery?.overdue">交期已延期</small></td>
            <template v-if="row.delivery">
              <td>{{ row.delivery.firstDelivered }} / {{ row.delivery.firstReceived }} {{ u9UnitName(row.unit) }}</td>
              <td>{{ row.delivery.originalPromise || '—' }}<small>{{ row.delivery.latestPromise || '—' }}</small></td>
              <td>{{ row.delivery.fullReceipt || '—' }}</td>
              <td><button v-if="row.delivery.canOpenFollowUp" type="button" class="pdm-text-action"
                :aria-label="'查看交付 ' + row.lotId.slice(0, 8)" @click="openFollow(row.project, row)">查看交付</button><span v-else>—</span></td>
            </template>
            <template v-else-if="row.quality">
              <td>{{ inspection(row.quality.first) }}</td><td>{{ inspection(row.quality.reinspection) }}</td>
              <td>{{ inspection(row.quality.unknown) }}</td><td>{{ row.quality.rounds }} 轮</td>
              <td>{{ row.quality.lastInspection ? productionEventTime(row.quality.lastInspection) : '—' }}</td>
              <td><button type="button" class="pdm-text-action" :aria-label="'查看质检返工 ' + row.lotId.slice(0, 8)"
                @click="trace = row">查看质检返工</button></td>
            </template>
          </tr>
        </SupplyDetailTable>
        <el-pagination layout="total, prev, pager, next" :total="result.total" :page-size="result.pageSize"
          :current-page="result.page" @current-change="page = $event" />
      </template>
    </template>
  </section>
</template>

<style scoped>
.supplier-profile{display:grid;grid-template-columns:minmax(0,1fr);align-content:start;gap:10px;min-width:0;min-height:0;overflow:auto;font:var(--pdm-font-size-body)/1.45 var(--pdm-font-ui)}
.supplier-profile__header{display:flex;flex-wrap:wrap;align-items:start;gap:8px}
.supplier-profile__header>div{flex:1 1 240px;min-width:0;overflow-wrap:anywhere}
.supplier-profile h2{margin:0;font-size:16px}.supplier-profile h3{margin:0;font-size:var(--pdm-font-size-heading)}
.supplier-profile p{margin:2px 0;color:var(--pdm-text-soft)}
.supplier-profile nav,.supplier-profile__filters{display:flex;flex-wrap:wrap;gap:var(--pdm-control-gap)}
.supplier-profile__fields{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,170px),1fr));gap:6px 14px;margin:0}
.supplier-profile__fields>div{min-width:0;padding:6px 8px;overflow-wrap:anywhere}
.supplier-profile__fields dt{color:var(--pdm-text-soft)}.supplier-profile__fields dd{margin:1px 0 0;font-variant-numeric:tabular-nums}
.supplier-profile__metrics{background:var(--pdm-table-header);border-radius:8px}
.supplier-profile :deep(.supply-detail-grid){max-width:100%;min-width:0;overflow:auto}
.supplier-profile :deep(table){width:100%;border-collapse:collapse}
.supplier-profile :deep(:is(td,th)){text-align:center;vertical-align:middle;padding:5px;border-bottom:1px solid var(--pdm-border-soft)}
.supplier-profile :deep(th){background:var(--pdm-table-header)}
.supplier-profile small{display:block;color:var(--pdm-text-soft)}
</style>
