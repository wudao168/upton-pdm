<script setup lang="ts">
import { computed } from 'vue'
import { standardCategoryIcon } from '../standardCategoryIcons'

const props = withDefaults(defineProps<{ iconKey?: string | null; categoryName?: string; size?: number; selected?: boolean }>(), { size: 15 })
const option = computed(() => standardCategoryIcon(props.iconKey, props.categoryName))
</script>

<template>
  <component :is="option.icon" :size="size"
    :filled="option.key === 'tag' && selected ? true : undefined"
    :data-category-icon="option.key" aria-hidden="true" />
</template>
