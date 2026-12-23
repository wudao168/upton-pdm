<script setup lang="ts">
import '../styles/category-manager.css'
import { computed, inject, reactive, ref, watch } from 'vue'
import { ElMessageBox } from 'element-plus'
import { ChevronRight } from '@lucide/vue'
import { deleteStandardLibraryCategory, PdmApiError, reorderStandardLibraryCategories, saveStandardLibraryCategory } from '../api'
import { pagePreferenceScopeKey, readPagePreference, writePagePreference } from '../pagePreference'
import { ElMessage } from '../statusMessage'
import { standardCategoryIcon, standardCategoryIconGroups } from '../standardCategoryIcons'
import { isUncategorized, standardCategoryCode, standardCategoryRevision, standardCategoryTree } from '../standardLibraryCategories'
import type { StandardLibraryCategory } from '../types'
import { userErrorMessage } from '../userErrorMessage'
import StandardCategoryIcon from './StandardCategoryIcon.vue'

const props = defineProps<{ token: string; categories: StandardLibraryCategory[]; reload: (removedId?: string) => Promise<void> }>()
const open = defineModel<boolean>({ required: true })
const categoryFormOpen = ref(false)
const categorySorting = ref(false)
const editingCategoryId = ref<string | null>(null)
const categoryForm = reactive({ name: '', code: '', iconKey: standardCategoryIcon().key, parentId: '' as string, sortOrder: 0, isActive: true, expectedRowVersion: null as number | null })
const saving = ref(false)
const busy = computed(() => saving.value || categorySorting.value)
const scope = inject(pagePreferenceScopeKey, undefined)
const branchPreference = computed(() => scope?.value ? `upton-plm-standard-category-branches:v1:${scope.value}` : '')
const expanded = ref(new Set<string>())
watch(branchPreference, key => {
  expanded.value = new Set()
  if (!key) return
  try {
    const saved: unknown = JSON.parse(readPagePreference(key) ?? '[]')
    if (Array.isArray(saved)) expanded.value = new Set(saved.filter((id): id is string => typeof id === 'string'))
  } catch { /* 损坏的浏览器偏好沿用默认折叠状态。 */ }
}, { immediate: true })

const managedCategories = computed(() => props.categories.filter(category => !isUncategorized(category)))

function toggleBranch(id: string) {
  if (expanded.value.has(id)) expanded.value.delete(id)
  else expanded.value.add(id)
  if (branchPreference.value) writePagePreference(branchPreference.value, JSON.stringify([...expanded.value]))
}

const flatCategoryRows = computed(() => {
  const categoriesById = new Map(managedCategories.value.map(category => [category.id, category]))
  const rows: { category: StandardLibraryCategory; depth: number; hasChildren: boolean }[] = []
  function visit(nodes: ReturnType<typeof standardCategoryTree>, depth: number) {
    for (const node of nodes) {
      rows.push({ category: categoriesById.get(node.id)!, depth, hasChildren: node.children.length > 0 })
      if (expanded.value.has(node.id)) visit(node.children, depth + 1)
    }
  }
  visit(standardCategoryTree(managedCategories.value, true), 0)
  return rows
})
const categoryPositions = computed(() => {
  const groups = new Map<string, StandardLibraryCategory[]>()
  for (const category of managedCategories.value) {
    const parentId = category.parentId ?? ''
    const siblings = groups.get(parentId) ?? []
    siblings.push(category)
    groups.set(parentId, siblings)
  }
  const positions = new Map<string, { siblings: StandardLibraryCategory[]; index: number }>()
  for (const siblings of groups.values()) {
    siblings.sort((a, b) => a.sortOrder - b.sortOrder || a.name.localeCompare(b.name, 'zh-CN'))
    siblings.forEach((item, index) => positions.set(item.id, { siblings, index }))
  }
  return positions
})

watch(open, closeCategoryEditor)

async function refresh(removedId?: string) {
  standardCategoryRevision.value++
  await props.reload(removedId)
}

function openCategoryEditor(category?: StandardLibraryCategory, parentId?: string) {
  const effectiveParentId = category?.parentId ?? parentId ?? ''
  const siblings = managedCategories.value.filter(item => (item.parentId ?? '') === effectiveParentId)
  editingCategoryId.value = category?.id ?? null
  Object.assign(categoryForm, { name: category?.name ?? '', code: category?.code ?? '', iconKey: standardCategoryIcon(category?.iconKey, category?.name).key, parentId: effectiveParentId, sortOrder: category?.sortOrder ?? Math.max(0, ...siblings.map(item => item.sortOrder)) + 10, isActive: category?.isActive ?? true, expectedRowVersion: category?.rowVersion ?? null })
  categoryFormOpen.value = true
}

function closeCategoryEditor() {
  categoryFormOpen.value = false
  editingCategoryId.value = null
}

async function saveCategory() {
  if (busy.value) return
  try {
    saving.value = true
    const parentId = categoryForm.parentId || null
    const existing = props.categories.find(item => item.id === editingCategoryId.value)
    const parentChanged = existing && existing.parentId !== parentId
    const siblings = managedCategories.value.filter(item => item.id !== editingCategoryId.value && (item.parentId ?? null) === parentId)
    const sortOrder = !existing || parentChanged ? Math.max(0, ...siblings.map(item => item.sortOrder)) + 10 : categoryForm.sortOrder
    const { iconKey, ...fields } = categoryForm
    const nextIconKey = !parentId && (!existing || iconKey !== standardCategoryIcon(existing.iconKey, existing.name).key)
      ? iconKey
      : undefined
    await saveStandardLibraryCategory({ ...fields, parentId, sortOrder, iconKey: nextIconKey }, props.token, editingCategoryId.value ?? undefined)
    closeCategoryEditor()
    await refresh()
    ElMessage.success('标准分类已保存')
  } catch (error) { ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '标准分类保存失败')) }
  finally { saving.value = false }
}

async function deleteCategory(category: StandardLibraryCategory) {
  if (busy.value) return
  try {
    saving.value = true
    await ElMessageBox.confirm(`仅无子分类且无成员时可删除“${category.name}”。`, '删除标准分类', { type: 'warning' })
    await deleteStandardLibraryCategory(category.id, category.rowVersion, props.token)
    if (editingCategoryId.value === category.id) closeCategoryEditor()
    await refresh(category.id)
    ElMessage.success('标准分类已删除')
  } catch (error) { if (error !== 'cancel' && error !== 'close') ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '标准分类删除失败')) }
  finally { saving.value = false }
}

async function toggleCategoryVisibility(category: StandardLibraryCategory) {
  if (busy.value) return
  const isHidden = !category.isHidden
  const { name, parentId, sortOrder, isActive, rowVersion } = category
  saving.value = true
  try {
    const saved = await saveStandardLibraryCategory({ name, parentId, sortOrder, isActive, isHidden, expectedRowVersion: rowVersion }, props.token, category.id)
    if (editingCategoryId.value === category.id && categoryForm.expectedRowVersion === rowVersion) {
      categoryForm.expectedRowVersion = saved.rowVersion
    }
    await refresh()
    ElMessage.success(isHidden ? '标准分类已从左侧隐藏' : '标准分类已恢复显示')
  } catch (error) {
    if (error instanceof PdmApiError && error.status === 409) await refresh()
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '标准分类显示状态更新失败'))
  } finally {
    saving.value = false
  }
}

function canMoveCategory(category: StandardLibraryCategory, direction: -1 | 1) {
  const position = categoryPositions.value.get(category.id)
  if (!position) return false
  const next = position.index + direction
  return next >= 0 && next < position.siblings.length
}

async function moveCategory(category: StandardLibraryCategory, direction: -1 | 1) {
  if (!canMoveCategory(category, direction) || busy.value) return
  const { index, siblings } = categoryPositions.value.get(category.id)!
  const reordered = [...siblings]
  ;[reordered[index], reordered[index + direction]] = [reordered[index + direction], reordered[index]]
  categorySorting.value = true
  try {
    await reorderStandardLibraryCategories(category.parentId ?? null, reordered.map(({ id, rowVersion }) => ({ id, rowVersion })), props.token)
    await refresh()
    ElMessage.success('分类顺序已更新')
  } catch (error) {
    await refresh()
    ElMessage.error(userErrorMessage(error instanceof Error ? error.message : '分类排序失败'))
  } finally {
    categorySorting.value = false
  }
}
</script>

<template>
  <el-dialog v-model="open" body-class="standard-category-manager-body" :close-on-click-modal="!busy" :close-on-press-escape="!busy" :show-close="!busy" title="标准分类维护" width="min(860px, calc(100vw - 32px))">
    <div class="category-manager" :class="{ 'is-editing': categoryFormOpen }">
      <section class="category-manager__list">
        <header class="category-manager__header"><div><strong>多级分类</strong><span>使用上下箭头调整同级顺序</span></div><el-button type="primary" size="small" :disabled="busy" @click="openCategoryEditor()">新增顶级分类</el-button></header>
        <div class="category-manager__rows">
          <div v-if="!flatCategoryRows.length" class="category-manager__empty">暂无标准分类</div>
          <div v-for="item in flatCategoryRows" :key="item.category.id" class="category-manager__row" :class="{ 'is-child': item.depth > 0 }">
            <div class="category-manager__name" :style="{ paddingLeft: `${item.depth * 20}px` }">
              <button v-if="item.hasChildren" type="button" class="category-toggle" :aria-expanded="expanded.has(item.category.id)"
                :aria-label="`${expanded.has(item.category.id) ? '折叠' : '展开'}${item.category.name}`" @click="toggleBranch(item.category.id)"><ChevronRight :size="14" aria-hidden="true" /></button>
              <span v-else class="category-toggle-placeholder" aria-hidden="true"></span>
              <StandardCategoryIcon v-if="!item.category.parentId" :icon-key="item.category.iconKey" :category-name="item.category.name" />
              <strong :title="item.category.name">{{ item.category.name }}</strong><span v-if="!item.depth">{{ item.category.code }}</span>
              <el-tag size="small" :type="item.category.isActive && !item.category.isHidden && !item.category.isHiddenInNavigation ? 'success' : 'info'">
                {{ item.category.isHidden ? '已隐藏' : item.category.isHiddenInNavigation ? '随上级隐藏' : item.category.isActive ? '启用' : '停用' }}
              </el-tag>
            </div>
            <div class="category-manager__actions">
              <el-button link :disabled="busy || !canMoveCategory(item.category, -1)" @click="moveCategory(item.category, -1)">上移</el-button>
              <el-button link :disabled="busy || !canMoveCategory(item.category, 1)" @click="moveCategory(item.category, 1)">下移</el-button>
              <el-button link type="primary" :disabled="busy" @click="openCategoryEditor(undefined, item.category.id)">添加子级</el-button>
              <el-button link :disabled="busy" @click="openCategoryEditor(item.category)">编辑</el-button>
              <el-button link :disabled="busy" @click="toggleCategoryVisibility(item.category)">{{ item.category.isHidden ? '恢复显示' : '隐藏' }}</el-button>
              <el-button link type="danger" :disabled="busy" @click="deleteCategory(item.category)">删除</el-button>
            </div>
          </div>
        </div>
      </section>
      <section class="category-manager__editor">
        <template v-if="categoryFormOpen">
          <h3>{{ editingCategoryId ? '编辑分类' : '新增分类' }}</h3>
          <el-form label-position="top" :disabled="busy">
            <el-form-item label="名称" required><el-input v-model="categoryForm.name" /></el-form-item>
            <el-form-item label="分类编号"><el-input :model-value="categoryForm.parentId ? standardCategoryCode(categories, categoryForm.parentId) : categoryForm.code" readonly :placeholder="categoryForm.parentId ? '沿用所属一级分类编号' : '保存时自动生成，如 UTJ-01'" /></el-form-item>
            <el-form-item label="上级分类"><el-select v-model="categoryForm.parentId" clearable placeholder="顶级分类"><el-option v-for="item in managedCategories.filter(value => value.id !== editingCategoryId)" :key="item.id" :label="item.name" :value="item.id" /></el-select></el-form-item>
            <el-form-item v-if="!categoryForm.parentId" label="图标">
              <el-select v-model="categoryForm.iconKey" aria-label="图标" placeholder="选择图标" filterable>
                <template #label="{ value, label }">
                  <span class="category-icon-option"><StandardCategoryIcon :icon-key="String(value)" />{{ label }}</span>
                </template>
                <el-option-group v-for="group in standardCategoryIconGroups" :key="group.label" :label="group.label">
                  <el-option v-for="option in group.options" :key="option.key" :label="option.label" :value="option.key">
                    <span class="category-icon-option"><StandardCategoryIcon :icon-key="option.key" />{{ option.label }}</span>
                  </el-option>
                </el-option-group>
              </el-select>
            </el-form-item>
            <el-form-item><el-switch v-model="categoryForm.isActive" active-text="启用" inactive-text="停用" /></el-form-item>
          </el-form>
          <div class="category-manager__editor-actions"><el-button :disabled="busy" @click="closeCategoryEditor">取消</el-button><el-button type="primary" :loading="saving" :disabled="busy" @click="saveCategory">保存</el-button></div>
        </template>
        <div v-else class="category-manager__placeholder"><strong>分类编辑</strong><p>在左侧新增顶级分类、添加子级或选择“编辑”。排序号由系统自动维护。</p></div>
      </section>
    </div>
    <template #footer><el-button class="pdm-danger-action" :disabled="busy" @click="open = false">关闭</el-button></template>
  </el-dialog>
</template>

<style scoped>
:global(.el-overlay-dialog .el-dialog .el-dialog__body.standard-category-manager-body) { overflow: hidden; }
.category-manager { height: 100%; min-height: 0; grid-template-rows: minmax(0, 1fr); }
.category-manager__list { display: flex; flex-direction: column; min-height: 0; }
.category-manager__header { flex: none; }
.category-manager__rows { flex: 1; min-height: 0; max-height: none; }
.category-manager__editor { min-height: 0; overflow: auto; }
.category-toggle, .category-toggle-placeholder { flex: 0 0 18px; width: 18px; }
.category-toggle { display: inline-grid; place-items: center; height: 22px; padding: 0; border: 0; border-radius: 4px; background: transparent; color: var(--pdm-muted); cursor: pointer; }
.category-toggle:hover { color: var(--pdm-theme-accent); }
.category-toggle:focus-visible { outline: 2px solid var(--pdm-theme-accent); }
.category-toggle[aria-expanded="true"] svg { transform: rotate(90deg); }
.category-icon-option { display: inline-flex; align-items: center; gap: 8px; }
.category-icon-option > svg, .category-manager__name > svg { flex: 0 0 auto; }
@media (max-width: 1000px) {
  .category-manager.is-editing { grid-template-rows: repeat(2, minmax(0, 1fr)); }
  .category-manager:not(.is-editing) .category-manager__editor { display: none; }
}
</style>
