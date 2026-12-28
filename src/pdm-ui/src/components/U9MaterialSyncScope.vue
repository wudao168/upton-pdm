<script setup lang="ts">
import { ChevronRight } from '@lucide/vue'
import { computed, ref } from 'vue'
import { buildCategoryTree, type CategoryTreeNode } from '../materialCategoryTree'
import type { U9MaterialSyncOption } from '../types'

const props = defineProps<{
  options: U9MaterialSyncOption[]
  disabled: boolean
}>()
const codes = defineModel<string[]>({ required: true })
const selectableCodes = computed(() => props.options.filter(item => item.selectable).map(item => item.code))
const selected = computed(() => new Set(codes.value))
const tree = computed(() => buildCategoryTree(props.options))
const collapsed = ref(new Set<string>())
type Node = CategoryTreeNode<U9MaterialSyncOption>
const rows = computed(() => {
  const result: { item: Node; depth: number }[] = []
  function visit(items: Node[], depth: number) {
    for (const item of items) {
      result.push({ item, depth })
      if (!collapsed.value.has(item.code)) visit(item.children, depth + 1)
    }
  }
  visit(tree.value, 0)
  return result
})

function toggleBranch(code: string) {
  if (!collapsed.value.delete(code)) collapsed.value.add(code)
}

function toggleCategory(item: Node) {
  if (props.disabled || !item.selectable) return
  const next = new Set(selected.value)
  if (!next.delete(item.code)) next.add(item.code)
  codes.value = selectableCodes.value.filter(code => next.has(code))
}

function disabledReason(item: Node) {
  if (!item.isActive) return 'U9C 无效'
  if (!item.isVisible) return 'PLM 不可见'
  if (!item.pdmKind) return '未映射业务分类'
  return '暂不可选'
}

function count(value?: number | null) {
  return value?.toLocaleString('zh-CN') ?? '待核对'
}
</script>

<template>
  <section class="sync-scope" aria-label="同步范围">
    <header>
      <h3>同步范围</h3>
      <span aria-live="polite">已选 {{ selected.size }} / {{ selectableCodes.length }} 个可用分类</span>
      <el-button native-type="button" :disabled="disabled || !selectableCodes.length || selectableCodes.every(code => selected.has(code))" @click="codes = [...selectableCodes]">全选</el-button>
      <el-button native-type="button" class="pdm-danger-action" :disabled="disabled || !selected.size" @click="codes = []">清空</el-button>
      <span class="pdm-muted">父子分类独立勾选，全选包含已折叠的可用分类。更改同步范围不影响开放创建。</span>
    </header>
    <div class="pdm-table-scroll">
      <table aria-label="同步范围及数量" data-pdm-column-layout="custom" data-pdm-min-width="620">
        <thead><tr>
          <th scope="col">分类</th><th scope="col">开放创建</th>
          <th scope="col">U9C数量</th><th scope="col">PLM数量</th><th scope="col">差异数量</th>
          <th scope="col">最近核对（北京时间）</th>
        </tr></thead>
        <tbody>
          <tr v-for="{ item, depth } in rows" :key="item.code">
            <td>
              <div class="category" :style="{ paddingInlineStart: depth * 18 + 'px' }">
                <button v-if="item.children.length" type="button" class="branch"
                  :aria-label="(collapsed.has(item.code) ? '展开' : '折叠') + item.name" :aria-expanded="!collapsed.has(item.code)"
                  @click="toggleBranch(item.code)"><ChevronRight :size="14" aria-hidden="true" /></button>
                <span v-else class="branch" />
                <label>
                  <input type="checkbox" :aria-label="'参与同步 ' + item.code + ' ' + item.name"
                    :checked="item.selectable && selected.has(item.code)" :disabled="disabled || !item.selectable"
                    @change="toggleCategory(item)" />
                  <span>{{ item.code }} {{ item.name }}<small v-if="!item.selectable" class="pdm-muted">{{ disabledReason(item) }}</small></span>
                </label>
              </div>
            </td>
            <td>{{ item.allowCreate ? '是' : '否' }}</td>
            <td>{{ count(item.u9Count) }}</td>
            <td>{{ count(item.plmCount) }}</td>
            <td :class="{ difference: item.differenceCount }">{{ count(item.differenceCount) }}</td>
            <td><slot name="time" :value="item.checkedAt" /></td>
          </tr>
          <tr v-if="!rows.length"><td colspan="6" class="pdm-muted">暂无料品分类，请先维护分类。</td></tr>
        </tbody>
      </table>
    </div>
    <p class="pdm-muted">各行只统计本级。U9C 数量取最近一轮已结束的对账中该分类的去重料号数（含补查），未核对或失败显示「待核对」。PLM 数量包含默认主档列表中未显示的停用料品和 BOM 母件。差异数量为两者之差的绝对值，不能直接当作缺失料号数。</p>
  </section>
</template>

<style scoped>
.sync-scope { margin: 12px 0; font-size: var(--pdm-font-size-body); }
header { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin-bottom: 8px; }
h3 { margin: 0; font-size: var(--pdm-font-size-heading); }
header .el-button + .el-button { margin-left: 0; }
p, small, header .pdm-muted { font-size: var(--pdm-font-size-caption); }
p { margin: 6px 0 0; line-height: 1.6; }
.pdm-table-scroll { max-height: clamp(200px, 32vh, 360px); }
table { width: 100%; min-width: 620px; table-layout: fixed; border-spacing: 0; font-variant-numeric: tabular-nums; }
th { position: sticky; top: 0; z-index: 1; background: var(--pdm-table-header); font-size: var(--pdm-font-size-heading); }
th:first-child { width: 35%; }
th:last-child { width: 22%; }
th:last-child, td:last-child { white-space: normal; }
th, td { padding: 4px 6px; height: 30px; border-bottom: 1px solid var(--pdm-border-soft); }
.category, label { display: flex; align-items: center; gap: 6px; min-width: 0; text-align: start; }
label span { white-space: normal; overflow-wrap: anywhere; }
input { flex-shrink: 0; }
small { display: inline-block; margin-inline-start: 6px; }
@media (max-width: 900px) {
  th, td { padding-inline: 4px; }
  small { display: block; margin-inline-start: 0; }
}
.branch { flex: 0 0 18px; display: inline-grid; place-items: center; height: 22px; padding: 0; color: var(--pdm-muted); background: none; border: none; }
.branch[aria-expanded="true"] svg { transform: rotate(90deg); }
.difference { color: var(--pdm-orange); font-weight: 600; }
</style>
