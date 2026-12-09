<script setup lang="ts">
import PersonName from './PersonName.vue'
import type { CalendarEvent } from '../projectCalendar'

defineProps<{
  event: CalendarEvent
  ownerName: string
  statusLabel: string
  canComplete: boolean
  busy: boolean
  error?: string
}>()

defineEmits<{ complete: []; open: [] }>()
</script>

<template>
  <div class="pc-event-card">
    <header>
      <strong>{{ event.title }}</strong>
      <span>{{ event.date }}</span>
    </header>
    <dl>
      <div><dt>项目</dt><dd>{{ event.code }} · {{ event.projectName }}</dd></div>
      <div><dt>负责人</dt><dd><PersonName :name="ownerName || '未分配'" /></dd></div>
      <div><dt>状态</dt><dd>{{ statusLabel }}</dd></div>
      <div v-if="event.baseline"><dt>基线日期</dt><dd>{{ event.baseline }}</dd></div>
      <div v-if="event.actual"><dt>实际日期</dt><dd>{{ event.actual }}</dd></div>
      <div><dt>说明</dt><dd>{{ event.detail || '暂无补充说明' }}</dd></div>
    </dl>
    <p v-if="error" role="alert" class="pc-todo-error">{{ error }}</p>
    <div class="pc-event-actions">
      <button v-if="canComplete" type="button" class="pdm-primary-action" :disabled="busy" @click="$emit('complete')">完成</button>
      <button type="button" class="pdm-primary-action pc-event-action" :class="event.tone" @click="$emit('open')">{{ event.kind === 'todo' ? '查看待办' : event.kind === 'risk' ? '查看项目' : '查看计划' }}</button>
    </div>
  </div>
</template>
