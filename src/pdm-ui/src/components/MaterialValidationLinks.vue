<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { ElMessage } from '../statusMessage'
import { requestJson } from '../api'
import { userErrorMessage } from '../userErrorMessage'
import type { ValidationCheckCatalog } from '../types'

interface Links { itemIds: string[], catalog: ValidationCheckCatalog, canManage: boolean }
const props = defineProps<{ materialId: string, token: string }>()
const data = ref<Links>()
const selected = ref<string[]>([])
const query = ref(''), category = ref(''), picking = ref(false), saving = ref(false), loading = ref(false), error = ref('')
const checked = ref<string[]>([])
const items = computed(() => data.value?.catalog.items ?? [])
const categories = computed(() => new Map(data.value?.catalog.categories.map(c => [c.id, c])))
const linked = computed(() => items.value.filter(i => selected.value.includes(i.id)))
const available = computed(() => items.value.filter(i => i.isActive && categories.value.get(i.categoryId)?.isActive
  && !selected.value.includes(i.id) && (!category.value || i.categoryId === category.value) && i.content.includes(query.value.trim())))
const dirty = computed(() => !!data.value && (data.value.itemIds.length !== selected.value.length || data.value.itemIds.some(id => !selected.value.includes(id))))
const url = () => `/api/materials/${props.materialId}/validation-links`
function apply(next: Links) { data.value = next; selected.value = [...next.itemIds] }
async function load() {
  error.value = ''; loading.value = true
  try { apply(await requestJson<Links>(url(), {}, props.token)) }
  catch (e) { error.value = userErrorMessage(e instanceof Error ? e.message : '验证内容加载失败，请重试。') }
  finally { loading.value = false }
}
async function save() {
  if (!data.value || !dirty.value || saving.value) return
  saving.value = true; error.value = ''
  try {
    apply(await requestJson<Links>(url(), { method: 'PUT', body: JSON.stringify({ expectedItemIds: data.value.itemIds, itemIds: selected.value }) }, props.token))
    ElMessage.success('料品验证关联已保存')
  } catch (e) { error.value = userErrorMessage(e instanceof Error ? e.message : '保存验证关联失败，请重试。') }
  finally { saving.value = false }
}
function openPicker() { checked.value = []; query.value = ''; category.value = ''; picking.value = true }
function addChecked() { selected.value = [...new Set([...selected.value, ...checked.value])]; picking.value = false }
onMounted(load)
</script>
<template>
  <section v-loading="loading" aria-label="料品验证内容" class="material-validation">
    <div v-if="data?.canManage" class="pdm-toolbar">
      <el-button type="primary" data-pdm-primary :disabled="saving" @click="openPicker">关联验证内容</el-button>
      <el-button data-pdm-primary :disabled="!dirty" :loading="saving" @click="save">保存关联</el-button>
    </div>
    <el-alert v-if="error" type="error" :closable="false" :title="error"><el-button link @click="load">重新载入</el-button></el-alert>
    <el-table :data="linked" max-height="380" empty-text="尚未关联验证内容">
      <el-table-column label="分类" width="100"><template #default="{ row }">{{ categories.get(row.categoryId)?.name }}</template></el-table-column>
      <el-table-column prop="content" label="验证内容" min-width="170"><template #default="{ row }">{{ row.content }}{{ !row.isActive || !categories.get(row.categoryId)?.isActive ? '（已停用）' : '' }}</template></el-table-column>
      <el-table-column v-if="data?.canManage" label="操作" width="74"><template #default="{ row }"><el-button link class="pdm-danger-action" :disabled="saving" @click="selected = selected.filter(id => id !== row.id)">解除</el-button></template></el-table-column>
    </el-table>
    <el-dialog v-model="picking" title="关联验证内容" width="min(680px, 94vw)" append-to-body>
      <div class="pdm-toolbar"><el-select v-model="category" clearable placeholder="全部分类" aria-label="验证分类"><el-option v-for="c in data?.catalog.categories.filter(c => c.isActive)" :key="c.id" :value="c.id" :label="c.name" /></el-select>
        <el-input v-model="query" clearable placeholder="搜索验证内容" aria-label="搜索验证内容" /></div>
      <el-checkbox-group v-model="checked" class="material-validation-options"><el-checkbox v-for="i in available" :key="i.id" :value="i.id">{{ categories.get(i.categoryId)?.name }} · {{ i.content }}</el-checkbox></el-checkbox-group>
      <el-empty v-if="!available.length" description="没有可选的验证内容" />
      <template #footer><el-button @click="picking = false">取消</el-button><el-button type="primary" data-pdm-primary :disabled="!checked.length" @click="addChecked">加入（{{ checked.length }}）</el-button></template>
    </el-dialog>
  </section>
</template>
<style scoped>
.material-validation .pdm-toolbar { margin-bottom: 8px; }
.material-validation-options { display: grid; max-height: 45vh; overflow-y: auto; padding: 8px 0; }
.material-validation-options :deep(.el-checkbox) { height: auto; min-height: 28px; white-space: normal; }
</style>
