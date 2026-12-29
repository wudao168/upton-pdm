<script setup lang="ts">
import { ref, watch } from 'vue'
import { ChevronDown, ChevronUp, GripVertical } from '@lucide/vue'
import { ElDialog } from 'element-plus'
import { ElMessage } from '../statusMessage'
import { PdmApiError, saveProductCategories } from '../api'
import type { ProductCatalog, ProductCategory } from '../projectProducts'

const props = defineProps<{ catalog: ProductCatalog; token: string }>()
const open = defineModel<boolean>({ required: true })
const emit = defineEmits<{ saved: [catalog: ProductCatalog] }>()
const entries = ref<(ProductCategory & { key: number })[]>([])
let nextKey = 0
const dragging = ref(-1)
const target = ref(-1)
function resetDrag() {
  dragging.value = target.value = -1
}
function move(from: number, to: number) {
  resetDrag()
  if (saving.value || from === to || from < 0 || to < 0 || to >= entries.value.length) return
  const [row] = entries.value.splice(from, 1)
  if (row) entries.value.splice(to, 0, row)
}
function startDrag(event: DragEvent, index: number) {
  if (saving.value || !event.dataTransfer) return
  dragging.value = index
  event.dataTransfer.effectAllowed = 'move'
  event.dataTransfer.setData('application/x-uplm-product-category', String(index))
  const row = (event.currentTarget as HTMLElement).parentElement
  if (row) event.dataTransfer.setDragImage(row, 12, 14)
}
function dragOver(event: DragEvent, index: number) {
  if (dragging.value < 0) return
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  target.value = index
}
const revision = ref(0)
const saving = ref(false)
const newId = '00000000-0000-0000-0000-000000000000'
watch(open, visible => {
  resetDrag()
  if (!visible) return
  entries.value = props.catalog.categories.map(c => ({ ...c, key: nextKey++ }))
  revision.value = props.catalog.revision
}, { immediate: true })
async function save() {
  if (saving.value) return
  const names = entries.value.map(c => c.name.trim().toUpperCase())
  if (names.some(name => !name)) return ElMessage.warning('请填写分类名称。')
  if (new Set(names).size !== names.length) return ElMessage.warning('产品分类名称不能重复。')
  saving.value = true
  try {
    const catalog = await saveProductCategories({ revision: revision.value, categories: entries.value.map(({ id, name, enabled }) => ({ id, name, enabled })) }, props.token)
    emit('saved', catalog)
    open.value = false
    ElMessage.success('产品分类已保存。')
  } catch (error) {
    ElMessage.error(error instanceof PdmApiError ? error.message : '产品分类保存失败，请刷新后重试。')
  } finally { saving.value = false }
}
</script>

<template>
  <ElDialog v-model="open" append-to-body title="产品分类管理" width="min(490px, 96vw)" :close-on-click-modal="false"
    :show-close="!saving" :close-on-press-escape="!saving">
    <div class="category-list">
      <div v-for="(category,index) in entries" :key="category.key" class="category-row"
        :class="{ 'is-dragging': dragging === index, 'drop-before': target === index && dragging > index,
          'drop-after': target === index && dragging >= 0 && dragging < index }"
        @dragover="dragOver($event, index)" @dragleave.self="target = -1"
        @drop.prevent.stop="move(dragging, index)">
        <span class="category-grip" :draggable="!saving && entries.length > 1" title="拖动排序"
          @dragstart="startDrag($event, index)" @dragend="resetDrag"><GripVertical :size="15" /></span>
        <input v-model="category.name" :aria-label="'分类名称 ' + (index+1)" placeholder="分类名称" maxlength="50" :disabled="saving">
        <label><input v-model="category.enabled" type="checkbox" :disabled="saving"> 启用</label>
        <span class="category-order">
          <button type="button" :disabled="saving || index === 0" :aria-label="`上移分类 ${index+1}`" title="上移"
            @click="move(index,index-1)"><ChevronUp :size="15" /></button>
          <button type="button" :disabled="saving || index === entries.length-1" :aria-label="`下移分类 ${index+1}`" title="下移"
            @click="move(index,index+1)"><ChevronDown :size="15" /></button>
        </span>
        <button v-if="category.id === newId" type="button" class="pdm-danger-action" :disabled="saving" @click="entries.splice(index,1)">移除</button>
      </div>
      <p v-if="!entries.length">暂无产品分类</p>
    </div>
    <template #footer>
      <div class="category-actions">
        <button type="button" class="pdm-primary-action" :disabled="saving" @click="entries.push({ id: newId, name: '', enabled: true, key: nextKey++ })">新增分类</button>
        <button type="button" class="pdm-secondary-action" :disabled="saving" @click="open = false">取消</button>
        <button type="button" class="pdm-primary-action" :disabled="saving" @click="save">保存分类</button>
      </div>
    </template>
  </ElDialog>
</template>

<style scoped>
.category-list { max-height:55vh; overflow:auto }
.category-row, .category-actions { display:flex; gap:6px; align-items:center; margin-block:8px }
.category-row { position:relative }
.category-grip, .category-order, .category-order button { display:inline-flex; align-items:center; justify-content:center }
.category-grip { color:var(--pdm-muted); user-select:none; height:28px }
.category-grip[draggable="true"] { cursor:grab }
.category-grip svg { pointer-events:none }
.category-row.is-dragging { opacity:.5 }
.category-row:is(.drop-before,.drop-after)::after { position:absolute; content:''; inset-inline:0; height:2px; background:var(--pdm-accent, var(--el-color-primary)) }
.category-row.drop-before::after { top:-5px }
.category-row.drop-after::after { bottom:-5px }
.category-order button { min-width:24px; width:24px; height:24px; padding:0; border:0; border-radius:999px; background:transparent; color:inherit }
.category-order button:hover:enabled { background:var(--pdm-surface-muted,var(--pdm-bg)) }
.category-order button:disabled { opacity:.3 }
@media (min-width:441px) {
  .category-list { display:grid; grid-template-columns:auto minmax(0,1fr) auto auto auto; column-gap:6px; padding-block:4px }
  .category-row, .category-list p { grid-column:1/-1 }
  .category-row { display:grid; grid-template-columns:subgrid; margin-block:4px }
}
@media (max-width:440px) {
  .category-row { flex-wrap:wrap }
  .category-list .category-row input:not([type=checkbox]) { flex-basis:calc(100% - 30px) }
  .category-row label { margin-inline-start:21px; margin-inline-end:auto }
}
.category-list input:not([type=checkbox]) { flex:1; width:100%; min-width:0; height:28px; border:1px solid var(--pdm-container-border,var(--pdm-border)); border-radius:8px; padding-inline:8px }
.category-list label { white-space:nowrap }
.category-actions > :first-child { margin-right:auto }
</style>
