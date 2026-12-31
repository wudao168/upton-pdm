<script setup lang="ts">
import { ref, shallowRef, watch } from 'vue'
import { readSupplyMonth, titles, type MonthFilters, type MonthPage, type MonthRow, type Drill } from '../supplyMonth'
import { u9UnitName } from '../u9Units'
const props = defineProps<{ token: string; month: string; filters: MonthFilters; drill: Drill; active: boolean; inline?: boolean }>()
defineEmits<{ trace: [row: MonthRow]; back: [] }>()
const data = shallowRef<MonthPage>(), page = ref(1), retry = ref(0), loading = ref(false), error = ref('')
watch(() => props.drill, () => { page.value = 1 })
watch(() => [props.active, props.drill, props.token, props.month, page.value, retry.value], async (_, __, cleanup) => {
  data.value = undefined
  error.value = ''
  if (!props.active || !props.token) return
  const controller = new AbortController()
  cleanup(() => controller.abort())
  loading.value = true
  try {
    const result = await readSupplyMonth(props.token, props.month, props.filters, controller.signal, props.drill, page.value)
    if (!controller.signal.aborted) data.value = result.details
  } catch {
    if (!controller.signal.aborted) error.value = '批次明细读取失败，请检查项目权限和网络后重试。'
  } finally {
    if (!controller.signal.aborted) loading.value = false
  }
}, { immediate: true })
</script>

<template>
  <section class="supply-month__rows" aria-label="月度原批次明细" :aria-busy="loading">
    <header class="pdm-toolbar">
      <button v-if="!inline" class="pdm-secondary-action" @click="$emit('back')">返回看板</button>
      <h3>{{ month }} · {{ titles[drill.metric] }}明细{{ drill.unit ? ' · ' + u9UnitName(drill.unit) : '' }}</h3>
      <slot />
      <span v-if="data">共 {{ data.total }} 条</span>
      <span v-if="data && data.total > data.pageSize" class="supply-month__pages">
        <button class="pdm-secondary-action" :disabled="data.page === 1" @click="page = data.page - 1">上一页</button>
        {{ data.page }} / {{ Math.ceil(data.total / data.pageSize) }}
        <button class="pdm-secondary-action" :disabled="data.page * data.pageSize >= data.total" @click="page = data.page + 1">下一页</button>
      </span>
    </header>
    <p v-if="error" role="alert">{{ error }} <button class="pdm-secondary-action" @click="retry++">重试</button></p>
    <p v-else-if="!data?.rows.length" class="pdm-empty-info">{{ loading ? '正在读取原批次…' : '暂无对应记录' }}</p>
    <div v-else class="pdm-column-scroll supply-month__table">
      <table aria-label="月度原批次" :data-pdm-min-width="data.rows[0]?.movement ? 1400 : 1860">
        <thead><tr><th>原批次</th><th>项目号 / 发布包</th><th>图号 / 名称</th><th>供应商</th>
          <template v-if="data.rows[0]?.movement"><th>业务日期</th><th>环节 / 结果</th><th>本次数量</th><th>说明</th></template>
          <th>批量</th><th>原承诺 / 最新</th><th>首收齐套</th>
          <template v-if="!data.rows[0]?.movement"><th>延期天数</th><th>首交 / 首收</th>
            <th>重交 / 重收</th><th>首检合格 / 判定</th><th>退回轮次</th><th>当月普通合格</th></template>
          <th>截至期末状态</th>
        </tr></thead>
        <tbody>
          <tr v-for="(row, index) in data.rows" :key="row.releaseId + row.lotId + index">
            <td :title="row.lotId">
              <button v-if="row.canTrace" type="button" @click="$emit('trace', row)">{{ row.lotId.slice(0, 8) }}</button>
              <span v-else>{{ row.lotId.slice(0, 8) }}<small>无追溯权限</small></span>
            </td>
            <td>{{ row.project }}<small>{{ row.package }}</small></td>
            <td>{{ row.drawing }} · {{ row.revision }}<small>{{ row.name }}</small></td><td>{{ row.supplier }}</td>
            <template v-if="row.movement">
              <td>{{ row.movement.date }}</td><td>{{ row.movement.result }}<small v-if="row.movement.round">第 {{ row.movement.round }} 轮</small></td>
              <td>{{ row.movement.quantity }} {{ u9UnitName(row.unit) }}</td>
              <td class="supply-month__note" :title="row.movement.reason">{{ row.movement.reason || '—' }}</td>
            </template>
            <td>{{ row.quantity || '—' }} {{ u9UnitName(row.unit) }}</td>
            <td>{{ row.original || '—' }}<small>{{ row.promise || '—' }}</small></td>
            <td>{{ row.fullReceipt || '—' }}</td>
            <template v-if="!row.movement">
              <td>{{ row.values.delayDays ?? '—' }}</td>
              <td>{{ row.values.delivered || 0 }} / {{ row.values.received || 0 }}</td>
              <td>{{ row.values.redelivered || 0 }} / {{ row.values.rereceived || 0 }}</td>
              <td>{{ row.values.firstPass || 0 }} / {{ row.values.inspected || 0 }}</td>
              <td>{{ row.values.rounds || 0 }}</td><td>{{ row.values.pass || 0 }}</td>
            </template>
            <td>{{ row.review || row.stage }}<small v-if="row.reworkPromise">返工交期 {{ row.reworkPromise }}</small></td>
          </tr>
        </tbody>
      </table>
    </div>
  </section>
</template>
