<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { planTodoKey, planTodoTitle, type PlanTodoGroup, type PlanTodoItem } from '../taskNotifications'

const props = defineProps<{ groups: PlanTodoGroup[] }>()
const emit = defineEmits<{ open: [item: PlanTodoItem] }>()
const key = ref('')
const selected = computed(() => key.value ? props.groups.find(group => planTodoKey(group) === key.value) : undefined)
watch(selected, group => { if (!group) key.value = '' })

function choose(item: PlanTodoItem) {
  key.value = ''
  emit('open', item)
}
function open(group: PlanTodoGroup) {
  if (group.items.length === 1) choose(group.items[0])
  else key.value = planTodoKey(group)
}
defineExpose({ open })
</script>

<template>
  <el-dialog v-if="selected" :model-value="true" title="计划待办明细" width="min(480px, calc(100vw - 32px))" append-to-body @close="key = ''">
    <strong>{{ planTodoTitle(selected) }} · 截止 {{ selected.dueDate }}</strong>
    <div class="plan-todo-list">
      <button v-for="item in selected.items" :key="item.projectId + item.taskId" type="button" class="pdm-text-action" @click="choose(item)">
        <span>{{ item.projectCode }}</span><span>查看任务</span>
      </button>
    </div>
  </el-dialog>
</template>

<style scoped>
.plan-todo-list { display: grid; gap: 6px; margin-top: 12px; max-height: 55dvh; overflow: auto; }
.plan-todo-list button { display: flex; width: 100%; justify-content: space-between; padding: 0 12px; min-height: 32px; border-radius: 999px; background: var(--pdm-surface-muted); }
</style>
