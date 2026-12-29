<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { BomSetPreviewRow } from '../bomSetConfigurations'
import { u9UnitName } from '../u9Units'

const props = defineProps<{ rows: BomSetPreviewRow[] }>()
const pageSize = 50
const page = ref(1)
const grid = ref<HTMLDivElement>()
const offset = computed(() => (page.value - 1) * pageSize)
const visible = computed(() => props.rows.slice(offset.value, offset.value + pageSize))
const requested = computed(() => props.rows.filter(row => row.quantity > 0).length)
watch(() => props.rows, () => { page.value = 1 })
watch([page, () => props.rows], () => { if (grid.value) grid.value.scrollTop = 0 })
</script>

<template>
  <section class="set-release" aria-label="按套发布抵扣明细">
    <p role="status">
      <strong>本次下发 {{ requested }} 项</strong>
      <span v-if="!requested && rows.length">已发布数量已满足本批需求。</span>
      <span v-else-if="requested < rows.length">已满足 {{ rows.length - requested }} 项</span>
    </p>
    <div ref="grid" class="pdm-table-scroll">
      <table class="pdm-edit-table" data-pdm-min-width="720" data-pdm-column-layout="custom">
        <colgroup>
          <col style="width: 16%"><col><col style="width: 52px">
          <col v-for="i in 5" :key="i" style="width: 11%">
        </colgroup>
        <thead>
          <tr>
            <th>物料编码</th><th>物料名称</th><th>单位</th>
            <th>本批需求</th><th>累计需求</th><th>累计已发</th><th>已抵扣</th><th>本次下发</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="row in visible" :key="row.materialKey">
            <td>{{ row.materialCode || '—' }}</td>
            <td>{{ row.name || '—' }}</td>
            <td>{{ u9UnitName(row.unit) || '—' }}</td>
            <td>{{ row.batchQuantity }}</td>
            <td>{{ row.targetQuantity }}</td>
            <td>{{ row.publishedQuantity }}</td>
            <td>{{ row.creditedQuantity }}</td>
            <td :class="{ 'has-demand': row.quantity > 0 }">{{ row.quantity }}</td>
          </tr>
          <tr v-if="!rows.length"><td colspan="8">暂无抵扣明细</td></tr>
        </tbody>
      </table>
    </div>
    <el-pagination v-if="rows.length > pageSize" v-model:current-page="page" :total="rows.length"
      :page-size="pageSize" layout="total, prev, pager, next" size="small" aria-label="抵扣明细分页" />
  </section>
</template>

<style scoped>
.set-release {
  flex: 1 1 auto;
  display: flex;
  flex-direction: column;
  gap: 8px;
  height: 100%;
  min-height: 180px;
  min-width: 0;
  font-size: var(--pdm-font-size-body);
}
.set-release p { margin: 0; display: flex; flex-wrap: wrap; gap: 12px; align-items: center; }
.set-release span { color: var(--pdm-muted); }
.set-release table { width: 100%; min-width: 720px; table-layout: fixed; }
.set-release thead { position: sticky; top: 0; z-index: 1; background: var(--pdm-table-header); }
.set-release th { white-space: nowrap; font-size: var(--pdm-font-size-heading); }
.set-release td { overflow-wrap: anywhere; text-align: center; }
.set-release .has-demand { font-weight: 600; background: var(--pdm-theme-accent-soft); }
</style>
