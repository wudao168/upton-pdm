<script setup lang="ts">
import { File } from '@lucide/vue'
import type { ProjectApplicationPresalesFile } from '../projectApplications'

defineProps<{
  files: ProjectApplicationPresalesFile[]
  draggable?: boolean
  disabled?: boolean
  selectedId?: string
  actionable?: boolean
}>()
defineEmits<{
  open: [file: ProjectApplicationPresalesFile]
  dragstart: [event: DragEvent, file: ProjectApplicationPresalesFile]
  dragend: []
}>()

function extension(name: string) {
  return name.match(/\.([a-z\d]{1,8})$/i)?.[1]?.toUpperCase() ?? ''
}
function shortName(name: string) {
  const suffix = extension(name)
  return suffix ? name.slice(0, -suffix.length - 1) : name
}
</script>

<template>
  <div class="presales-file-tiles">
    <button v-for="file in files" :key="file.id" type="button" class="presales-file-tile"
      :draggable="draggable && !disabled" :disabled="disabled || !actionable"
      :aria-label="file.fileName" :aria-pressed="draggable ? selectedId === file.id : undefined"
      :title="`${file.fileName} · ${file.length.toLocaleString('zh-CN')} B`"
      @click="$emit('open', file)" @dragstart="$emit('dragstart', $event, file)" @dragend="$emit('dragend')">
      <span class="presales-file-tile__icon" :data-format="extension(file.fileName)" aria-hidden="true">
        <span v-if="extension(file.fileName)">{{ extension(file.fileName) }}</span>
        <File v-else :size="16" />
      </span>
      <span class="presales-file-tile__name">{{ shortName(file.fileName) }}</span>
    </button>
    <slot v-if="!files.length" name="empty" />
  </div>
</template>

<style scoped>
.presales-file-tiles { display: flex; flex-wrap: wrap; align-content: flex-start; gap: 4px; min-width: 0; }
.presales-file-tile {
  display: grid; justify-items: center; align-content: center; gap: 4px; width: 84px; max-width: 100%;
  min-height: 59px; padding: 4px; border: 1px solid transparent; border-radius: 8px;
  background: transparent; color: var(--pdm-text); font: inherit; user-select: none;
}
.presales-file-tile[draggable="true"] { cursor: grab; }
.presales-file-tile:not(:disabled):is(:hover,[aria-pressed="true"]) {
  background: var(--pdm-theme-accent-soft); border-color: var(--pdm-container-border, var(--pdm-border));
}
.presales-file-tile:not(:disabled):focus-visible { outline: 2px solid var(--pdm-theme-accent); outline-offset: -2px; }
.presales-file-tile__icon {
  --file-color: var(--pdm-blue);
  display: grid; place-items: center; position: relative; min-width: 32px; padding-inline: 3px; height: 34px; padding-top: 4px;
  border-radius: 4px; border: 1px solid color-mix(in srgb, var(--file-color) 48%, var(--pdm-border));
  background: color-mix(in srgb, var(--file-color) 8%, var(--pdm-surface)); color: var(--file-color);
  font-size: var(--pdm-font-size-caption); font-weight: 650;
}
.presales-file-tile__icon::after {
  content: ''; position: absolute; right: 0; top: 0; width: 7px; height: 7px;
  border-left: 1px solid currentColor; border-bottom: 1px solid currentColor; border-radius: 0 2px;
}
.presales-file-tile__icon[data-format="PDF"] { --file-color: var(--pdm-danger); }
.presales-file-tile__icon:is([data-format="XLS"], [data-format="XLSX"], [data-format="CSV"]) { --file-color: var(--pdm-green); }
.presales-file-tile__icon[data-format^="SLD"] { letter-spacing: -.08em; }
.presales-file-tile__name { width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-size: var(--pdm-font-size-caption); }
</style>
