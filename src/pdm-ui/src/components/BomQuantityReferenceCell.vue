<script setup lang="ts">
import { computed } from 'vue'

const props = defineProps<{
  reference?: {
    title: string
    published: string
    total: string
    source: string
    hasPublished: boolean
    belowTotal: boolean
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
      <span :class="{ 'is-published': reference.hasPublished }">{{ reference.published }}</span>
      <span :class="{ 'is-total-source-mismatch': reference.sourceMismatch }">
        <span :class="{ 'is-published-quantity-lower': reference.belowTotal }">{{ reference.total }}</span><span>/</span>
        <i v-if="reference.manual" class="pdm-bom-manual-source-icon" role="img" aria-label="手工新增" />
        <span v-else>{{ reference.source }}</span>
      </span>
    </div>
  </td>
</template>

<style scoped>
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
