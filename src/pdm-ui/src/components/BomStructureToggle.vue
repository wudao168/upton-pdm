<script setup lang="ts">
defineProps<{ expanded: boolean }>()
</script>

<template>
  <button type="button" class="pdm-bom-structure-toggle" :aria-expanded="expanded">
    <span class="pdm-bom-structure-arrow" aria-hidden="true" />
  </button>
</template>

<style scoped>
.pdm-bom-structure-arrow {
  --bom-arrow-size: 14px;
  display: block;
  flex: none;
  width: var(--bom-arrow-size);
  height: var(--bom-arrow-size);
  background-color: var(--pdm-action-confirm);
  mask: url('../assets/bom-relation-arrow.svg') center / contain no-repeat;
  transform: rotate(-90deg);
}
.pdm-bom-structure-toggle[aria-expanded="true"] > .pdm-bom-structure-arrow {
  transform: none;
}
</style>
