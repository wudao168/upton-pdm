<script setup lang="ts">
import { computed } from 'vue'
import { ElOption, ElSelect } from 'element-plus'
import { Trash2 } from '@lucide/vue'
import { newProjectProduct, productTags, type ProductCatalog, type ProjectProduct } from '../projectProducts'

const props = defineProps<{
  catalog?: ProductCatalog | null
  editable?: boolean
  disabled?: boolean
  manage?: boolean
}>()
const rows = defineModel<ProjectProduct[] | null>({ default: () => [] })
const emit = defineEmits<{ manage: [] }>()
const tags = computed(() => productTags([...(props.catalog?.tags ?? []), ...(rows.value ?? []).flatMap(row => row.tags)]))
const categories = computed(() => props.catalog?.categories ?? [])
function add() {
  rows.value = [...(rows.value ?? []), newProjectProduct()]
}
</script>

<template>
  <section class="application-products" aria-label="产品信息" v-if="editable || rows?.length">
    <header>
      <h3>产品信息</h3>
      <div v-if="editable || manage" class="product-actions">
        <slot name="before-actions" />
        <button v-if="manage" type="button" class="pdm-secondary-action" :disabled="disabled" @click="emit('manage')">分类管理</button>
        <button v-if="editable" type="button" class="pdm-primary-action" data-pdm-primary :disabled="disabled || (rows?.length ?? 0) >= 200" @click="add">添加产品</button>
      </div>
    </header>
    <div v-if="rows?.length" class="product-list">
      <table aria-label="产品信息列表" data-pdm-column-layout="custom">
        <colgroup><col style="width:23%"><col style="width:19%"><col style="width:21%"><col><col v-if="editable" style="width:44px"></colgroup>
        <thead><tr><th :class="{ required: editable }">名称</th><th>型号</th><th :class="{ required: editable }">分类</th><th :class="{ required: editable }">标签</th><th v-if="editable">操作</th></tr></thead>
        <tbody><tr v-for="(row, index) in rows" :key="row.id">
          <template v-if="editable">
            <td><input v-model="row.name" :aria-label="'产品名称 ' + (index+1)" aria-required="true" placeholder="必填" maxlength="100" :disabled="disabled"></td>
            <td><input v-model="row.model" :aria-label="'产品型号 ' + (index+1)" placeholder="选填" maxlength="100" :disabled="disabled"></td>
            <td><ElSelect v-model="row.categoryId" clearable filterable :value-on-clear="null" :aria-label="'产品分类 ' + (index+1)" aria-required="true" placeholder="选择分类" :disabled="disabled" no-data-text="请联系管理员添加分类">
              <ElOption v-for="category in categories.filter(c => c.enabled || c.id === row.categoryId)" :key="category.id"
                :label="category.name + (category.enabled ? '' : '（停用）')" :value="category.id" :disabled="!category.enabled" />
            </ElSelect></td>
            <td><ElSelect class="product-tag-picker" :model-value="row.tags" multiple filterable allow-create default-first-option :reserve-keyword="false"
              :multiple-limit="30" :aria-label="'产品标签 ' + (index+1)" aria-required="true" placeholder="选择或输入后回车" :disabled="disabled"
              no-data-text="输入标签后按回车添加" @update:model-value="row.tags = productTags($event)">
              <ElOption v-for="tag in tags" :key="tag" :label="tag" :value="tag" />
            </ElSelect></td>
            <td><button type="button" class="pdm-danger-action remove-product" :disabled="disabled || rows.length === 1" :aria-label="'删除产品 ' + (index+1)"
              @click="rows = rows?.filter(r => r.id !== row.id)"><Trash2 :size="14" /></button></td>
          </template>
          <template v-else>
            <td>{{ row.name }}</td><td>{{ row.model || '—' }}</td><td>{{ row.categoryName || '—' }}</td>
            <td><span v-for="tag in row.tags" :key="tag" class="product-tag">{{ tag }}</span><template v-if="!row.tags.length">—</template></td>
          </template>
        </tr></tbody>
      </table>
    </div>
  </section>
</template>

<style scoped>
.application-products { container-type:inline-size; min-width:0; flex:none; padding-block:6px 10px; font-size:var(--pdm-font-size-body) }
.application-products header { display:flex; align-items:center; flex-wrap:wrap; gap:6px; margin-bottom:6px }
.product-actions { display:flex; align-items:center; justify-content:flex-end; flex-wrap:wrap; gap:6px; margin-left:auto }
.application-products h3 { flex:none; margin:0; font-size:var(--pdm-font-size-heading) }
.product-list { overflow:auto; border:1px solid var(--pdm-container-border,var(--pdm-border)); border-radius:8px }
.product-list table { width:100%; min-width:0; border-collapse:collapse; table-layout:fixed }
.product-list th, .product-list td { padding:5px; text-align:center; vertical-align:middle; overflow-wrap:anywhere }
.product-list .required::before { content:'*'; margin-right:3px; color:var(--pdm-danger, var(--el-color-danger)) }
.product-list th { font-size:var(--pdm-font-size-heading); background:var(--pdm-surface-muted, var(--pdm-bg)) }
.product-list td { border-top:1px solid var(--pdm-container-border,var(--pdm-border)) }
.product-list input { width:100%; min-width:0; height:24px; padding:0 6px; text-align:center; border:1px solid var(--pdm-container-border,var(--pdm-border)); border-radius:8px }
.product-list :deep(.el-select__wrapper) { min-height:24px; height:auto; padding-block:2px }
.product-list .remove-product { width:24px; min-width:24px; padding:0; height:24px }
.product-tag { display:inline-block; margin:2px; max-width:100%; border-radius:8px; padding:2px 7px; background:var(--pdm-accent-soft, var(--pdm-bg)) }
@layer pdm-button-sizing {
  :root body .product-list table td :deep(.el-select.product-tag-picker),
  :root body .product-list table td :deep(.el-select.product-tag-picker > .el-select__wrapper) {
    height:auto !important; min-height:24px !important; max-height:none !important; padding-block:2px !important
  }
}
.product-list :deep(.el-select__placeholder) { pointer-events:none }
@container (max-width:570px) {
  .product-list :is(colgroup, thead) { display:none }
  .product-list :is(table,tbody) { display:block }
  .product-list tr { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); padding:6px }
  .product-list tr + tr { border-top:1px solid var(--pdm-border) }
  .product-list td { border:0; white-space:normal }
  .product-list td::before { display:block; color:var(--pdm-muted); font-size:var(--pdm-font-size-caption); margin-bottom:3px }
  .product-list td:nth-child(1)::before { content:'名称' }
  .product-list td:nth-child(2)::before { content:'型号' }
  .product-list td:nth-child(3)::before { content:'分类' }
  .product-list td:nth-child(4)::before { content:'标签' }
  .product-list tr:has(.remove-product) td:nth-child(1)::before { content:'名称 *' }
  .product-list tr:has(.remove-product) td:nth-child(3)::before { content:'分类 *' }
  .product-list tr:has(.remove-product) td:nth-child(4)::before { content:'标签 *' }
  .product-list td:nth-child(4) { grid-column:1/-1; grid-row:3 }
  .product-list td:nth-child(5) { grid-row:2; grid-column:2; align-self:end }
}
</style>
