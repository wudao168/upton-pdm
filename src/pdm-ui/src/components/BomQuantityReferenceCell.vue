<script setup lang="ts">
import { computed } from 'vue'
import type { bomReleaseProgress } from '../bomQuantities'

const props = defineProps<{
  reference?: {
    title: string
    published: string
    total: string
    source: string
    progress: ReturnType<typeof bomReleaseProgress>
    sourceMismatch: boolean
    manual: boolean
  }
  wearPart?: boolean
}>()
const title = computed(() => props.wearPart ? '统计清单，不参与发布' : props.reference?.title)
</script>

<template>
  <td class="pdm-bom-quantity-reference" :aria-label="title" :title="title">
    <span v-if="wearPart" class="pdm-wear-part-no-release">不参与发布</span>
    <div v-else-if="reference" class="pdm-bom-quantity-reference-line">
      <span :class="{ 'is-published': reference.progress === 'complete', 'has-pending-release': reference.progress === 'pending' }">{{ reference.published }}</span>
      <span :class="{ 'is-total-source-mismatch': reference.sourceMismatch }">
        {{ reference.total }}/<i v-if="reference.manual" class="pdm-bom-manual-source-icon" role="img" aria-label="手工新增" />
        <span v-else>{{ reference.source }}</span>
      </span>
    </div>
  </td>
</template>

<style scoped>
.pdm-bom-quantity-reference-line {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 8px;
  font-variant-numeric: tabular-nums;
}
.pdm-bom-quantity-reference-line > :is(.is-published, .has-pending-release, .is-total-source-mismatch) {
  padding-inline: 4px;
  border-radius: 3px;
  font-weight: 600;
}
.is-published { color: var(--pdm-green); background: var(--pdm-green-soft); }
.has-pending-release { color: var(--pdm-text); background: var(--pdm-change-highlight); }
.is-total-source-mismatch { color: var(--pdm-danger); background: var(--pdm-danger-soft); }
.pdm-wear-part-no-release{color:var(--pdm-muted);font-weight:600}
.pdm-bom-manual-source-icon {
  display: inline-block;
  width: 14px;
  height: 14px;
  vertical-align: -2px;
  background-color: var(--pdm-action-confirm);
  mask: url('../assets/bom-manual-source.svg') center / contain no-repeat;
}
</style>
