<script setup lang="ts">
defineProps<{ expanded: boolean }>()
</script>

<template>
  <button type="button" class="pdm-bom-structure-toggle" :aria-expanded="expanded">
    <span class="pdm-bom-structure-arrow" aria-hidden="true" />
  </button>
</template>

<style scoped>
.pdm-bom-structure-toggle {
  --bom-arrow-size: 14px;
}
.pdm-bom-structure-arrow {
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

<style>
:root body button.pdm-bom-structure-toggle[aria-expanded][type="button"]:focus-visible {
  position: relative;
  outline: none !important;
}
.pdm-bom-structure-toggle[aria-expanded]:focus-visible::after {
  position: absolute;
  inset: 50% auto auto 50%;
  box-sizing: border-box;
  width: calc(var(--bom-arrow-size, 14px) + 4px);
  height: calc(var(--bom-arrow-size, 14px) + 4px);
  border: 1px solid var(--pdm-theme-accent);
  border-radius: 50%;
  transform: translate(-50%, -50%);
  pointer-events: none;
  content: '';
}
</style>
