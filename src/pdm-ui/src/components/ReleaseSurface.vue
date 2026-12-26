<script setup lang="ts">
import { ref, provide } from 'vue'
import { panelHeaderActionsKey } from '../panelHeaderActions'

defineProps<{ inline: boolean; title: string; busy: boolean }>()
const open = defineModel<boolean>({ required: true })
const actions = ref<HTMLElement>()
provide(panelHeaderActionsKey, actions)
</script>

<template>
  <section v-if="inline" class="release-surface" aria-label="发布管理">
    <div class="release-surface__bar">
      <slot name="tabs" />
      <div ref="actions" class="pdm-panel-header-actions" />
    </div>
    <slot />
  </section>
  <el-drawer v-else v-model="open" class="release-surface-drawer" :title="title"
    :close-on-click-modal="false" :show-close="!busy" :close-on-press-escape="!busy"
    size="min(1680px, calc(100vw - 24px))" destroy-on-close>
    <template #header="{ titleId }"><div :id="titleId"><slot name="tabs" /></div></template>
    <slot />
  </el-drawer>
</template>

<style scoped>
.release-surface {display:flex;flex-direction:column;min-height:0;min-width:0;flex:1 1 0;gap:6px}
.release-surface__bar {display:flex;flex-wrap:wrap;align-items:center;justify-content:space-between;gap:6px}
.release-surface__bar .pdm-panel-header-actions {margin-left:auto;min-width:0;flex-wrap:wrap}
:global(.release-surface-drawer .el-drawer__body) {display:flex;flex-direction:column;min-height:0;overflow:hidden}
:global(.release-surface-drawer .pdm-panel-topbar) {flex-wrap:wrap}
:global(.release-surface-drawer .pdm-panel-topbar-title) {overflow:visible;flex:1 1 auto}
:global(.release-surface-drawer .pdm-panel-header-actions) {flex-wrap:wrap}
</style>
