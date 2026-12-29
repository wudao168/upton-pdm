<script setup lang="ts">
import { computed } from 'vue'
import { ElSelect, ElOption } from 'element-plus'
import { productFilterOptions, type ProductFilter } from '../projectProducts'
import type { ProjectSummary } from '../types'

const props = defineProps<{ projects: ProjectSummary[] }>()
const filter = defineModel<ProductFilter>({ required: true })
const options = computed(() => productFilterOptions(props.projects))
</script>

<template>
  <ElSelect :model-value="filter.categoryId" clearable filterable aria-label="产品分类筛选" placeholder="产品分类"
    @update:model-value="filter = { ...filter, categoryId: $event || '' }">
    <ElOption v-for="[id, name] in options.categories" :key="id" :value="id" :label="name" />
  </ElSelect>
  <ElSelect :model-value="filter.tag" clearable filterable aria-label="产品标签筛选" placeholder="产品标签"
    @update:model-value="filter = { ...filter, tag: $event || '' }">
    <ElOption v-for="tag in options.tags" :key="tag" :value="tag" :label="tag" />
  </ElSelect>
</template>
