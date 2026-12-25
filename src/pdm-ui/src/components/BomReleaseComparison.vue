<script setup lang="ts">
import { ElDrawer } from 'element-plus'
import { computed, ref, shallowRef, watch } from 'vue'
import { compareReleaseSnapshots, compareSnapshotTime, indexSnapshotMaterials, snapshotDrawingRevision,
  snapshotQuantityKind, snapshotScopeLabel } from '../bomReleaseComparison'
import type { BomComparisonSnapshot, BomFieldChange, BomSnapshotComparisonRow } from '../bomReleaseComparison'
import type { BomItem } from '../types'
import { u9UnitName } from '../u9Units'

const props = defineProps<{ snapshots: BomComparisonSnapshot[] }>()
const differencesOnly = ref(true)
const baselineId = ref('')
const detailOpen = ref(false)
const detailSelection = shallowRef<{ row: BomSnapshotComparisonRow; index: number }>()
const viewport = ref<HTMLElement>()
const page = ref(1)
const pageSize = 50
const selected = computed(() => props.snapshots.slice().sort(compareSnapshotTime))
const indexed = computed(() => selected.value.map(indexSnapshotMaterials))
const baselineIndex = computed(() => Math.max(0, selected.value.findIndex(snapshot => snapshot.id === baselineId.value)))
const baseline = computed(() => selected.value[baselineIndex.value])
const columns = computed(() => selected.value.map((snapshot, index) => ({ snapshot, index, scope: snapshotScopeLabel(snapshot) }))
  .filter(column => column.index !== baselineIndex.value))
const comparison = computed(() => compareReleaseSnapshots(selected.value, baseline.value?.id, indexed.value))
const showDifferences = computed(() => differencesOnly.value && columns.value.length > 0)
const rows = computed(() => showDifferences.value ? comparison.value.rows.filter(row => row.hasDifference) : comparison.value.rows)
const pageCount = computed(() => Math.max(1, Math.ceil(rows.value.length / pageSize)))
const pageRows = computed(() => rows.value.slice((page.value - 1) * pageSize, page.value * pageSize))

const detail = computed(() => {
  const selection = detailSelection.value
  if (!selection || !baseline.value) return undefined
  const { row, index } = selection
  const column = selected.value[index]
  const base = row.cells[baselineIndex.value]
  const cell = row.cells[index]
  if (!column || !base || !cell) return undefined
  return {
    row, column, cell, base,
    baseDrawing: snapshotDrawingRevision(base.item, baseline.value),
    currentDrawing: snapshotDrawingRevision(cell.item, column),
  }
})

const quantityText = (item?: BomItem) => item ? `${item.quantity} ${u9UnitName(item.unit || '')}`.trim() : '未包含'
const changeText = ({ label, before, after }: BomFieldChange) => `${label} ${before} → ${after}`

function openDetail(row: BomSnapshotComparisonRow, index: number) {
  detailSelection.value = { row, index }
  detailOpen.value = true
}

watch([selected, baselineIndex, differencesOnly], () => {
  page.value = 1
  detailOpen.value = false
  if (viewport.value) viewport.value.scrollTop = 0
})
watch(page, () => { if (viewport.value) viewport.value.scrollTop = 0 })
</script>

<template>
  <section v-if="baseline" class="bom-release-comparison" aria-label="BOM发布包多选对比">
    <header class="bom-release-comparison__toolbar">
      <label class="bom-release-comparison__baseline-picker">对比基准
        <select :value="baseline.id" aria-label="选择对比基准" @change="baselineId = ($event.target as HTMLSelectElement).value">
          <option v-for="snapshot in selected" :key="snapshot.id" :value="snapshot.id">
            {{ snapshot.label }}{{ snapshot.packageNumber && snapshot.packageNumber !== snapshot.label ? ` · ${snapshot.packageNumber}` : '' }}
          </option>
        </select>
      </label>
      <label><input v-model="differencesOnly" type="checkbox" :disabled="!columns.length">仅看差异</label>
      <span v-if="snapshotScopeLabel(baseline) || columns.some(column => column.scope)" class="pdm-muted">局部快照标注覆盖范围，长交期列显示本次下发量</span>
    </header>

    <div ref="viewport" class="bom-release-comparison__scroll" :style="{ '--comparison-count': columns.length }"
      tabindex="0" role="region" aria-label="发布版本对比表，可横向滚动">
      <table class="bom-release-comparison__table" data-pdm-column-layout="custom" data-pdm-min-width>
        <colgroup><col class="is-code"><col class="is-name"><col class="is-baseline"><col v-for="column in columns" :key="column.snapshot.id" class="is-version"></colgroup>
        <thead><tr>
          <th scope="col" class="is-code">料号</th>
          <th scope="col" class="is-name">名称 / 型号</th>
          <th scope="col" class="is-baseline" :title="baseline.packageNumber || baseline.label">
            <strong>{{ baseline.label }}</strong><small>基准 · {{ snapshotScopeLabel(baseline) || snapshotQuantityKind(baseline) }}</small>
          </th>
          <th v-for="{ snapshot, index, scope } in columns" :key="snapshot.id" scope="col" class="is-version" :data-version="snapshot.id"
            :title="[snapshot.packageNumber, snapshot.releasedAt.slice(0, 10), scope].filter(Boolean).join(' · ')">
            <strong>{{ snapshot.label }}</strong>
            <small>{{ scope ? `${scope} · ` : '' }}新增 {{ comparison.counts[index]?.added }}　修改 {{ comparison.counts[index]?.changed }}　删除 {{ comparison.counts[index]?.removed }}</small>
          </th>
        </tr></thead>
        <tbody>
          <tr v-for="row in pageRows" :key="row.key" :data-material="row.material.drawingNumber">
            <td class="is-code" :title="row.material.drawingNumber" v-stocked-material.highlight="row.material.drawingNumber">{{ row.material.drawingNumber || '未编码' }}</td>
            <td class="is-name" :title="[row.material.name, row.material.specification, row.material.brand].filter(Boolean).join(' · ')" v-stocked-material="row.material.drawingNumber">
              {{ row.material.name }}<small v-if="row.material.specification && row.material.specification !== row.material.name"> · {{ row.material.specification }}</small>
            </td>
            <td class="is-baseline">
              <button v-if="row.cells[baselineIndex]?.item?.sourceDocumentId" type="button" class="bom-release-comparison__value"
                :title="`查看基准物料详情 ${row.material.drawingNumber}`" @click="openDetail(row, baselineIndex)">{{ quantityText(row.cells[baselineIndex]?.item) }}</button>
              <span v-else>{{ quantityText(row.cells[baselineIndex]?.item) }}</span>
            </td>
            <td v-for="{ snapshot, index } in columns" :key="snapshot.id" class="is-version" :data-status="row.cells[index]?.status">
              <template v-if="row.cells[index]?.status === 'changed'">
                <button type="button" class="bom-release-comparison__value" :title="row.cells[index]!.changes.map(changeText).join('；')" @click="openDetail(row, index)">
                  <span class="bom-release-comparison__status is-changed">
                    <span class="bom-release-comparison__change">{{ changeText(row.cells[index]!.changes[0]!) }}</span>
                    <span v-if="row.cells[index]!.changes.length > 1" class="bom-release-comparison__more">+{{ row.cells[index]!.changes.length - 1 }}</span>
                  </span>
                </button>
              </template>
              <span v-else-if="row.cells[index]?.status === 'added'" class="bom-release-comparison__status is-added">新增 · {{ quantityText(row.cells[index]?.item) }}</span>
              <span v-else-if="row.cells[index]?.status === 'removed'" class="bom-release-comparison__status is-removed">删除</span>
              <span v-else-if="row.cells[index]?.status === 'outside-scope'" class="pdm-muted">基准未包含 · {{ quantityText(row.cells[index]?.item) }}</span>
              <span v-else-if="row.cells[index]?.status === 'missing'" class="pdm-muted">未包含</span>
              <button v-else-if="row.cells[index]?.item?.sourceDocumentId" type="button" class="bom-release-comparison__value"
                :title="`查看物料详情 ${row.material.drawingNumber}`" @click="openDetail(row, index)">{{ quantityText(row.cells[index]?.item) }}</button>
              <span v-else>{{ quantityText(row.cells[index]?.item) }}</span>
            </td>
          </tr>
        </tbody>
      </table>
      <p v-if="!rows.length" class="bom-release-comparison__empty">{{ showDifferences ? '无物料差异' : '所选版本无物料' }}</p>
    </div>

    <footer class="pdm-bom-pagination" aria-label="发布对比分页">
      <span>显示 {{ rows.length }} / {{ comparison.rows.length }} 项物料</span>
      <template v-if="pageCount > 1">
        <button type="button" class="pdm-secondary-action" aria-label="对比上一页" :disabled="page === 1" @click="page--">‹</button>
        <span>{{ page }} / {{ pageCount }}</span>
        <button type="button" class="pdm-secondary-action" aria-label="对比下一页" :disabled="page === pageCount" @click="page++">›</button>
      </template>
    </footer>

    <ElDrawer v-model="detailOpen" title="物料对比详情" :size="'min(620px, 100vw)'" destroy-on-close>
      <div v-if="detail" class="bom-release-comparison__detail">
        <strong>{{ detail.row.material.drawingNumber }} · {{ detail.row.material.name }}</strong>
        <table>
          <thead><tr><th scope="col">字段</th><th scope="col">基准 {{ baseline.label }}</th><th scope="col">{{ detail.column.label }}</th></tr></thead>
          <tbody>
            <tr v-for="change in detail.cell.changes" :key="change.field"><td>{{ change.label }}</td><td>{{ change.before }}</td><td>{{ change.after }}</td></tr>
            <tr v-if="!detail.cell.changes.some(change => change.field === 'quantity' || change.field === 'unit')">
              <td>数量 / 单位</td><td>{{ quantityText(detail.base.item) }}</td><td>{{ quantityText(detail.cell.item) }}</td>
            </tr>
            <tr v-if="detail.baseDrawing || detail.currentDrawing"><td>图纸版次</td><td>{{ detail.baseDrawing || '—' }}</td><td>{{ detail.currentDrawing || '—' }}</td></tr>
          </tbody>
        </table>
      </div>
    </ElDrawer>
  </section>
</template>

<style scoped>
.bom-release-comparison{display:flex;flex-direction:column;flex:1;min-width:0;min-height:0;gap:4px;container-type:inline-size;font-size:var(--pdm-font-size-body)}
.bom-release-comparison__toolbar{display:flex;align-items:center;flex-wrap:wrap;gap:6px 12px;padding:3px 6px}
.bom-release-comparison__toolbar label{display:flex;align-items:center;gap:5px}
.bom-release-comparison__toolbar input{accent-color:var(--pdm-theme-accent)}
.bom-release-comparison__baseline-picker select{width:min(220px,50cqi);height:var(--pdm-button-default);border:1px solid var(--pdm-container-border,var(--pdm-border));border-radius:999px;padding-inline:8px;background:var(--pdm-surface);color:var(--pdm-text);font:inherit}
.bom-release-comparison__scroll{flex:1;min-height:0;overflow:auto;border:1px solid var(--pdm-container-border,var(--pdm-border));--code-width:clamp(82px,15cqi,116px);--name-width:clamp(88px,19cqi,164px);--baseline-width:clamp(80px,17cqi,146px);--version-width:220px}
.bom-release-comparison__table{table-layout:fixed;border-collapse:separate;border-spacing:0;width:calc(var(--code-width) + var(--name-width) + var(--baseline-width) + var(--version-width) * var(--comparison-count));font-variant-numeric:tabular-nums}
.bom-release-comparison col.is-code{width:var(--code-width)}
.bom-release-comparison col.is-name{width:var(--name-width)}
.bom-release-comparison col.is-baseline{width:var(--baseline-width)}
.bom-release-comparison col.is-version{width:var(--version-width)}
.bom-release-comparison__table :is(th,td){padding:0 7px;box-sizing:border-box;border-bottom:1px solid var(--pdm-container-border,var(--pdm-border));white-space:nowrap;overflow:hidden;text-overflow:ellipsis;text-align:center;vertical-align:middle}
.bom-release-comparison__table th{position:sticky;top:0;height:44px;z-index:2;background:var(--pdm-table-header);font-size:var(--pdm-font-size-heading)}
.bom-release-comparison__table th :is(strong,small){display:block;overflow:hidden;text-overflow:ellipsis}
.bom-release-comparison__table small{color:var(--pdm-muted);font-size:var(--pdm-font-size-caption);font-weight:normal}
.bom-release-comparison__table td{height:32px;line-height:20px;background:var(--pdm-surface)}
.bom-release-comparison__table tr:nth-child(even) td{background:var(--pdm-surface-muted)}
.bom-release-comparison__table td.is-name{text-align:left}
.bom-release-comparison__table :is(th,td):is(.is-code,.is-name,.is-baseline){position:sticky;left:0;z-index:1}
.bom-release-comparison__table :is(th,td).is-name{left:var(--code-width)}
.bom-release-comparison__table :is(th,td).is-baseline{left:calc(var(--code-width) + var(--name-width));border-right:1px solid var(--pdm-container-border,var(--pdm-border))}
.bom-release-comparison__table th:is(.is-code,.is-name,.is-baseline){z-index:3}
.bom-release-comparison__value,.bom-release-comparison__status{display:inline-flex;align-items:center;gap:4px;max-width:100%;height:24px;min-height:0;padding-inline:4px;border:0;border-radius:4px;background:transparent;color:inherit;font:inherit;vertical-align:middle}
.bom-release-comparison__value{padding-inline:0}
.bom-release-comparison__value:is(:hover,:focus-visible){outline:1px solid currentColor}
.bom-release-comparison__change{min-width:0;overflow:hidden;text-overflow:ellipsis}
.bom-release-comparison__more{flex-shrink:0}
.bom-release-comparison .is-changed{color:var(--pdm-orange);background:var(--pdm-orange-soft)}
.bom-release-comparison .is-added{color:var(--pdm-green);background:var(--pdm-green-soft)}
.bom-release-comparison .is-removed{color:var(--pdm-danger);background:var(--pdm-danger-soft)}
.bom-release-comparison__empty{padding:16px 8px;text-align:center;color:var(--pdm-muted)}
.bom-release-comparison__detail{display:grid;gap:12px;color:var(--pdm-text);font-size:var(--pdm-font-size-body)}
.bom-release-comparison__detail table{width:100%;table-layout:fixed;border-collapse:collapse}
.bom-release-comparison__detail :is(td,th){padding:6px;text-align:center;overflow-wrap:anywhere;border-bottom:1px solid var(--pdm-container-border,var(--pdm-border))}
.bom-release-comparison__detail th{background:var(--pdm-table-header)}
</style>
