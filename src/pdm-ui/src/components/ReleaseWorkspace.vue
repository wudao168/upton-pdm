<script setup lang="ts">
import PanelActions from './PanelActions.vue'
import { onActivated, onDeactivated, ref } from 'vue'

defineProps<{ contentOnly?: boolean }>()
const active = ref(true)
onActivated(() => { active.value = true })
onDeactivated(() => { active.value = false })
</script>

<template>
  <section class="release-workspace" :class="{ 'is-content-only': contentOnly }" data-review-scope>
    <PanelActions v-if="active && $slots.actions">
      <div class="release-workspace__actions"><slot name="actions" /></div>
    </PanelActions>
    <div class="release-workspace__body">
      <aside v-if="!contentOnly" class="release-workspace__side" data-pdm-native-scroll>
        <div class="release-workspace__info" data-pdm-native-scroll><slot name="info" /></div>
        <div v-if="$slots.history" class="release-workspace__history" data-pdm-native-scroll><slot name="history" /></div>
      </aside>
      <div class="release-workspace__content">
        <div v-if="$slots.progress" class="release-workspace__progress"><slot name="progress" /></div>
        <div class="release-workspace__main" data-pdm-native-scroll>
          <slot v-if="contentOnly" name="info" />
          <slot />
        </div>
      </div>
    </div>
  </section>
</template>

<style scoped>
:global(.pdm-release-required) { color: var(--pdm-danger); margin-inline-start: 3px; }
.release-workspace,.release-workspace__content,.release-workspace__main,.release-workspace__side {
  display:flex; flex-direction:column; gap:8px; min-width:0; min-height:0; flex:1 1 0;
}
.release-workspace { container:release / inline-size; color:var(--pdm-text); font-size:var(--pdm-font-size-body); height:100%; }
.release-workspace__actions { display:flex; align-items:center; justify-content:flex-end; gap:6px; flex-wrap:wrap; min-width:0; }
.release-workspace__actions:empty,.release-workspace__progress:empty,.release-workspace__history:empty { display:none }
.release-workspace__body {
  display:grid; grid-template-columns:clamp(296px,27%,400px) minmax(0,1fr);
  grid-template-rows:minmax(0,1fr); flex:1 1 0; min-height:0; min-width:0; gap:10px; padding:6px;
}
.release-workspace__side { overflow:auto; padding:4px; margin:-4px; }
.release-workspace__info,.release-workspace__history,.release-workspace__main,.release-workspace__progress {
  box-sizing:border-box; min-width:0; background:var(--pdm-surface); border-radius:var(--pdm-stat-card-radius);
  box-shadow:var(--pdm-stat-card-shadow); padding:12px; overflow-wrap:anywhere;
}
.release-workspace__info { flex:0 0 auto }
.release-workspace__history { flex:1 1 auto; min-height:150px; overflow:auto; }
.release-workspace__history :deep(header) { display:flex; align-items:center; justify-content:space-between; flex-wrap:wrap; gap:4px; }
.release-workspace__progress { flex:none; padding:9px 12px; }
.release-workspace__content { overflow:auto; padding:4px; margin:-4px; }
.release-workspace__main { overflow:auto; min-height:220px; padding:10px; }
@container release (max-width:1000px) {
  .release-workspace__body { grid-template-columns: minmax(260px,30%) minmax(0,1fr); gap:7px; }
  .release-workspace__main,.release-workspace__info,.release-workspace__history { padding:9px; }
}
@container release (max-width:730px) {
  .release-workspace__body { display:flex; flex-direction:column; overflow:auto; }
  .release-workspace__content,.release-workspace__side { display:contents; }
  .release-workspace__history { order:4; flex:0 0 auto; max-height:250px; }
  .release-workspace__main { flex:1 0 auto; max-height:max(380px,68dvh); }
}
.release-workspace.is-content-only { container:none; height:auto; }
.is-content-only > .release-workspace__body,
.is-content-only > .release-workspace__body > .release-workspace__content,
.is-content-only > .release-workspace__body > .release-workspace__content > .release-workspace__main { display:contents; }
</style>
