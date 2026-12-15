<script setup lang="ts">
import { ref, watch } from 'vue'
import { requestJson } from '../api'
import type { GageSummary } from '../gageStudy'
import { canOpenCalculatorHistoryRow } from '../designTools/calculatorHistory'
import SearchField from './SearchField.vue'

const props = withDefaults(defineProps<{token: string; active: boolean; route?: string; recordPrefix?: string; studyName?: string}>(), {
  route: '/api/design-tools/gage', recordPrefix: 'CG', studyName: '量具分析',
})
const emit = defineEmits<{create: []; open: [id: string]}>()
type Row = GageSummary & {project: string; projectName: string; customer: string; product: string}
const keyword = ref(''), customer = ref('')
const filters = ref({q: '', customer: ''})
const page = ref(1), size = ref(20), total = ref(0)
const rows = ref<Row[]>([]), pending = ref(false), error = ref('')
const savedTime = new Intl.DateTimeFormat('zh-CN', {dateStyle:'short', timeStyle:'medium', hour12:false})
function formatSaved(value: string) {
  const timestamp = Date.parse(/(?:Z|[+-]\d\d:\d\d)$/i.test(value) ? value : value + 'Z')
  return Number.isFinite(timestamp) ? savedTime.format(timestamp) : '—'
}
function search() {
  page.value = 1
  filters.value = {q: keyword.value.trim(), customer: customer.value.trim()}
}
function resize(value: number) {
  size.value = value
  page.value = 1
}
function openFromRow(event: MouseEvent, id: string) {
  if (props.active && canOpenCalculatorHistoryRow(event)) emit('open', id)
}
watch([() => props.token, () => props.active, filters, page, size], async ([token, active, query, current, limit], _, cleanup) => {
  rows.value = []
  if (!active || !token) total.value = 0
  error.value = ''
  pending.value = active && !!token
  if (!pending.value) return
  const request = new AbortController()
  cleanup(() => request.abort())
  const params = new URLSearchParams({...query, page:String(current), pageSize:String(limit)})
  try {
    const result = await requestJson<{items:Row[]; total:number}>(props.route + '/records?' + params,
      {cache:'no-store', signal:request.signal}, token)
    if (request.signal.aborted) return
    total.value = result.total
    const last = Math.max(1, Math.ceil(result.total / limit))
    if (current > last) page.value = last
    else rows.value = result.items
  } catch {
    if (!request.signal.aborted) error.value = '记录查询失败，请检查网络及当前公司权限后重试。'
  } finally {
    if (!request.signal.aborted) pending.value = false
  }
}, {immediate:true})
</script>

<template>
  <section class="cycle-history" :aria-label="studyName + '记录查询'">
    <div class="cycle-history__toolbar">
      <button type="button" data-pdm-primary @click="$emit('create')">新建</button>
      <el-input v-model="customer" class="cycle-history__customer" placeholder="客户名称" aria-label="按客户名称筛选" maxlength="160" clearable @clear="search" @keydown.enter.prevent="search"/>
      <SearchField class="cycle-history__search" @search="search">
        <input v-model="keyword" type="search" maxlength="160" :aria-label="'搜索' + studyName + '报告'" placeholder="报告、项目、客户或产品" @keydown.enter.prevent="search"/>
      </SearchField>
    </div>
    <div v-if="error" class="cycle-history__error" role="alert">{{error}} <button class="pdm-secondary-action" @click="search">重试</button></div>
    <div class="cycle-history__scroll">
      <table class="pdm-fit-columns cycle-history__table" data-pdm-min-width="900" :aria-label="'已保存的' + studyName + '报告'" :aria-busy="pending">
        <colgroup><col class="cycle-history__number"><col><col><col><col><col><col class="cycle-history__person"><col class="cycle-history__time"><col class="cycle-history__action"></colgroup>
        <thead><tr><th v-for="name in ['项目号','项目名称','客户名称','产品名称','报告编号','报告名称','保存人','保存时间','操作']" :key="name" scope="col">{{name}}</th></tr></thead>
        <tbody>
          <tr v-for="row in rows" :key="row.id" class="cycle-history__record-row" @click="openFromRow($event, row.id)">
            <td v-for="(value, i) in [row.project,row.projectName,row.customer,row.product,recordPrefix+'-'+row.id.toUpperCase(),row.title,row.author || '姓名待补充']" :key="i" :title="value">{{value || '—'}}</td>
            <td><time :datetime="row.saved">{{formatSaved(row.saved)}}</time></td>
            <td><div class="cycle-history__actions"><button type="button" class="pdm-text-action" @click="$emit('open',row.id)">打开</button></div></td>
          </tr>
          <tr v-if="pending || (!error && !rows.length)"><td colspan="9" class="cycle-history__empty" role="status">
            {{pending ? '正在查询…' : filters.q || filters.customer ? '没有符合条件的分析报告。' : '暂无已保存的分析报告。'}}
          </td></tr>
        </tbody>
      </table>
    </div>
    <el-pagination v-if="!error" v-model:current-page="page" class="cycle-history__pagination" :aria-label="studyName + '报告分页'"
      :total="total" :page-size="size" :page-sizes="[20,50,100]" :disabled="pending" layout="total, sizes, prev, pager, next" @update:page-size="resize"/>
  </section>
</template>

<style scoped src="../designTools/calculatorHistory.css"></style>
<style scoped>
.cycle-history { overflow:auto; font-size:var(--pdm-font-size-body) }
.cycle-history__table td { overflow:hidden; text-overflow:ellipsis }
</style>
