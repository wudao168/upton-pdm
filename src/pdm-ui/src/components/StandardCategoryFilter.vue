<script setup lang="ts">
import { computed, inject } from 'vue'
import type { StandardLibraryCategory } from '../types'
import { isUncategorized, standardCategoryTree } from '../standardLibraryCategories'
import { standardCategoryBranchPreferenceKey } from '../standardCategoryPreference'
import CategoryNavigation from './CategoryNavigation.vue'
import StandardCategoryIcon from './StandardCategoryIcon.vue'
const props = withDefaults(defineProps<{ categories: StandardLibraryCategory[]; modelValue: string; includeInactive?: boolean; ariaLabel?: string; showUnclassifiedPlaceholder?: boolean }>(), { ariaLabel: '标准物料分类筛选', showUnclassifiedPlaceholder: true })
const emit = defineEmits<{ 'update:modelValue': [id: string] }>()
const branchPreferenceKey = inject(standardCategoryBranchPreferenceKey, undefined)
const tree = computed(() => {
  const nodes = standardCategoryTree(props.categories, props.includeInactive)
  if (props.showUnclassifiedPlaceholder && !props.categories.some(isUncategorized)) nodes.push({ id: '__unclassified__', label: '未分类', isActive: true, children: [] })
  return nodes
})
</script>

<template>
  <CategoryNavigation class="standard-category-filter" :nodes="tree" :model-value="modelValue" :aria-label="ariaLabel"
    collapse-other-root-branches :branch-preference-key="branchPreferenceKey" @update:model-value="emit('update:modelValue', $event)">
    <template #icon="{ node, level, selected }">
      <StandardCategoryIcon v-if="level === 1 && !node.parentId" :icon-key="node.iconKey" :category-name="node.label" :selected="selected" />
    </template>
    <template v-if="$slots.actions" #actions><slot name="actions" /></template>
  </CategoryNavigation>
</template>
