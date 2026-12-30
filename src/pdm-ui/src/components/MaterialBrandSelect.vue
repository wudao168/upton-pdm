<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { listMaterialBrandCatalog, type MaterialBrand } from '../api'
import { ElMessage } from '../statusMessage'
const props = defineProps<{ token: string; modelValue?: string | null; disabled?: boolean; canRequest?: boolean }>()
const emit = defineEmits<{ 'update:modelValue': [value: string] }>()
const brands = ref<MaterialBrand[]>([]), loading = ref(false), query = ref('')
const key = (value?: string | null) => value?.trim().toUpperCase() ?? ''
const names = (brand: MaterialBrand) => [brand.name, ...(brand.previousNames ?? [])]
const matches = computed(() => brands.value.filter(brand => !query.value || names(brand)
  .some(name => key(name).includes(key(query.value)))))
const pendingRequest = computed(() => props.canRequest && !loading.value && !!key(props.modelValue)
  && !brands.value.some(brand => names(brand).some(name => key(name) === key(props.modelValue))))
function filterBrands(value: string) {
  query.value = value
}

function select(value?: string) {
  const match = brands.value.find(brand => names(brand).some(name => key(name) === key(value)))
  emit('update:modelValue', match?.isActive ? match.name : key(value))
  query.value = ''
}
const legacyValue = computed(() => props.modelValue && !brands.value.some(brand => brand.name === props.modelValue) ? props.modelValue : '')
onMounted(async () => { loading.value = true; try { brands.value = await listMaterialBrandCatalog(props.token) } catch { ElMessage.error('品牌库读取失败，请刷新后重试。') } finally { loading.value = false } })
</script>
<template>
  <el-select :model-value="modelValue ?? ''" filterable clearable :allow-create="canRequest" default-first-option
    :filter-method="filterBrands" :disabled="disabled" :loading="loading"
    :placeholder="canRequest ? '搜索或输入新品牌' : '从品牌库选择品牌'" aria-label="品牌" @update:model-value="select">

    <el-option v-if="legacyValue" :label="legacyValue" :value="legacyValue" disabled />
    <el-option v-for="brand in matches" :key="brand.id" :label="`${brand.name}${brand.isActive ? '' : '（已停用）'}`" :value="brand.name" :disabled="!brand.isActive" />
  </el-select>
  <span v-if="pendingRequest" class="pdm-material-brand-approval-hint">新品牌随料品提交标准化审核</span>
</template>

<style scoped>
.pdm-material-brand-approval-hint { font-size: var(--pdm-font-size-caption); }
</style>
