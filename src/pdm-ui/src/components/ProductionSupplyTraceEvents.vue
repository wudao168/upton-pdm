<script setup lang="ts">
import { productionEventTime, productionMovementNote } from '../productionTracking'
import type { SupplyEvent } from '../productionSupply'
import { useUserDisplayName } from '../userDisplay'
import PersonName from './PersonName.vue'
import SupplyDetailTable from './SupplyDetailTable.vue'

const displayUserName = useUserDisplayName()
defineProps<{
  label: string
  events: SupplyEvent[]
  describe: (event: SupplyEvent) => string
  related?: (event: SupplyEvent) => { id: string; title: string } | undefined
}>()
defineEmits<{ jump: [id: string] }>()
</script>

<template>
  <SupplyDetailTable :label="label" :columns="['环节／结果', '发生时间', '本次数量', '经办人', '备注']"
    :empty="!events.length" :min-width="590">
    <tr v-for="(event, index) in events" :key="event.id || index" :data-supply-event="event.id">
      <td>{{ describe(event) }}
        <button v-if="related?.(event)" type="button" class="pdm-text-action" @click="$emit('jump', related!(event)!.id)">
          查看{{ related!(event)!.title }}
        </button>
      </td>
      <td>{{ event.occurredAt ? productionEventTime(event.occurredAt) : event.date }}</td>
      <td>{{ event.quantity }}</td>
      <td><PersonName :name="event.operator || '姓名待补充'" /></td>
      <td>{{ productionMovementNote(event.reason, event.kind, displayUserName) || '—' }}</td>
    </tr>
  </SupplyDetailTable>
</template>
