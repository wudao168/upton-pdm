<script setup lang="ts">
import PersonName from './PersonName.vue'

defineProps<{ name: string; label: string; action?: () => void }>()
</script>

<template>
  <button v-if="action" type="button" class="pdm-text-action" :aria-label="'分配' + label" :title="name ? label + ' · 点击修改人员' : '分配' + label" @click="action()">
    <PersonName v-if="name" :name="name" />
    <span v-else class="staff-vacancy">分配</span>
  </button>
  <PersonName v-else-if="name" :name="name" />
  <span v-else class="staff-vacancy-readonly" :title="label + '未分配（只读）'">未分配</span>
</template>

<style scoped>
button:hover :deep(.pdm-person-name__text),button:focus-visible :deep(.pdm-person-name__text){text-decoration:underline;text-underline-offset:2px}
.staff-vacancy{display:inline-block;padding:0 9px;border-radius:999px;background:#ffec99;color:#674800;font-size:var(--pdm-font-size-caption);line-height:20px;white-space:nowrap}
.staff-vacancy-readonly{color:var(--pdm-muted);white-space:nowrap}
button:hover .staff-vacancy,button:focus-visible .staff-vacancy{background:#ffda45}
</style>
