<script setup lang="ts">
import { computed, ref, shallowRef, watch } from 'vue'
import { PdmDatePicker as ElDatePicker } from '../datePickers'
import { readSupplySummary, type SupplyProjectSummary } from '../productionSupply'
import { u9UnitName } from '../u9Units'
import SearchField from './SearchField.vue'
import ProductionSupplyOverview from './ProductionSupplyOverview.vue'
import '../styles/production-lists.css'

const props = defineProps<{ token: string; active: boolean; monthly: boolean }>()
defineEmits<{ project: [code: string] }>()
const month = ref(new Date(Date.now() + 8 * 3600000).toISOString().slice(0, 7))
const projects = shallowRef<SupplyProjectSummary[]>([])
const search = ref(''), secondary = ref(false), refresh = ref(0), error = ref(''), loading = ref(false)
const tabs = computed(() => props.monthly ? ['月度交付', '质量问题'] : ['整体交付', '项目齐套率'])
const visible = computed(() => projects.value.filter(p => (p.project + ' ' + p.name).toLowerCase().includes(search.value.trim().toLowerCase())))
watch(() => props.monthly, () => { secondary.value = false; search.value = '' })
watch(() => [props.token, props.active, props.monthly, month.value, refresh.value], async (_, __, invalidate) => {
  const request = new AbortController()
  invalidate(() => request.abort())
  projects.value = []
  error.value = ''
  if (!props.active || !props.token) return
  loading.value = true
  try {
    const result = await readSupplySummary(props.token, props.monthly ? month.value : '', request.signal)
    if (!request.signal.aborted) projects.value = result
  } catch {
    if (!request.signal.aborted) error.value = '读取外协汇总失败，请检查项目跟单权限及网络后刷新。'
  } finally { if (!request.signal.aborted) loading.value = false }
}, { immediate: true })
</script>

<template>
  <section class="production-list" :aria-label="monthly ? '外协月度看板' : '外协项目交付总览'" :aria-busy="loading">
    <div class="pdm-toolbar">
      <button v-for="(label, i) in tabs" :key="label" class="pdm-secondary-action" :aria-pressed="secondary === Boolean(i)" @click="secondary = Boolean(i)">{{ label }}</button>
      <el-date-picker v-if="monthly" v-model="month" type="month" value-format="YYYY-MM" format="YYYY-MM" :clearable="false" aria-label="业务月份" />
      <SearchField><input v-model="search" type="search" aria-label="搜索外协项目" placeholder="项目号/名称"></SearchField>
      <button class="pdm-secondary-action" :disabled="loading" @click="refresh++">刷新</button>
    </div>
    <div v-if="error" role="alert">{{ error }}</div>
    <ProductionSupplyOverview v-else-if="!monthly" :projects="visible" :kit="secondary" :loading="loading"
      @project="$emit('project', $event)" />
    <template v-else>
      <div>非标件外协 · {{ visible.length }} 个项目 · 按当月实际流水统计，返工后复检单独计次。</div>
      <div class="production-list__grid">
        <table>
          <thead><tr><th>项目号</th><th>项目名称</th><th>单位</th>
            <template v-if="secondary"><th>合格</th><th>返工</th><th>报废</th></template>
            <template v-else><th>交货</th><th>质量收货</th><th>合格</th></template>
            <th>操作</th>
          </tr></thead>
          <tbody v-for="p in visible" :key="p.project">
            <tr v-for="r in p.totals" :key="r.unit"><td>{{ p.project }}</td><td>{{ p.name }}</td><td>{{ u9UnitName(r.unit) }}</td>
              <template v-if="secondary"><td>{{ r.qualified }}<small v-if="r.conceded"> · 让步 {{ r.conceded }}</small></td><td>{{ r.rework }}<small v-if="r.returned"> · 退货 {{ r.returned }}</small></td><td>{{ r.scrap }}</td></template>
              <template v-else><td>{{ r.delivered }}</td><td>{{ r.received }}</td><td>{{ r.qualified }}<small v-if="r.conceded"> · 让步 {{ r.conceded }}</small></td></template>
              <td><button @click="$emit('project', p.project)">查看主表</button></td>
            </tr>
          </tbody>
        </table>
        <p v-if="!visible.length" class="pdm-empty-info">{{ loading ? '正在汇总外协数据…' : '暂无符合条件的外协记录' }}</p>
      </div>
    </template>
  </section>
</template>
