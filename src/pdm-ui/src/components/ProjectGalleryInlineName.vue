<script setup lang="ts">
import { nextTick, ref, useId, watch } from 'vue'
import { projectFileExtension } from '../projectFileNames'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{
  fileName: string
  editable: boolean
  disabled?: boolean
  saveName: (name: string) => Promise<void>
}>()

const input = ref<HTMLInputElement>()
const startButton = ref<HTMLButtonElement>()
const editing = ref(false)
const saving = ref(false)
const draft = ref('')
const error = ref('')
const errorId = useId()

async function start() {
  if (!props.editable || props.disabled) return
  draft.value = props.fileName
  editing.value = true
  await nextTick()
  input.value?.focus()
  input.value?.setSelectionRange(0, draft.value.length - projectFileExtension(draft.value).length)
}

function finish(restoreFocus = false) {
  editing.value = false
  error.value = ''
  if (restoreFocus) void nextTick(() => startButton.value?.focus({ preventScroll: true }))
}

async function save(restoreFocus: boolean) {
  if (!editing.value || !props.editable || props.disabled || saving.value) return
  const name = (input.value?.value ?? draft.value).trim()
  if (!name || projectFileExtension(name) !== projectFileExtension(props.fileName)) {
    error.value = '请输入文件名，并保留原扩展名。'
    return
  }
  if (name === props.fileName) {
    finish(restoreFocus)
    return
  }
  saving.value = true
  error.value = ''
  try {
    await props.saveName(name)
    finish(restoreFocus)
  } catch (cause) {
    error.value = cause instanceof Error ? userErrorMessage(cause.message) : '重命名失败，请重试。'
  } finally {
    saving.value = false
    if (editing.value && restoreFocus) void nextTick(() => input.value?.focus({ preventScroll: true }))
  }
}

function saveOnEnter(event: KeyboardEvent) {
  if (event.isComposing || event.keyCode === 229) return
  event.preventDefault()
  void save(true)
}

watch(() => props.editable, allowed => { if (!allowed) finish() })
</script>

<template>
  <span class="gallery-inline-name">
    <template v-if="editing">
      <input ref="input" v-model="draft" class="gallery-inline-name__input" aria-label="文件名称"
        title="回车或点击空白处保存，Esc 取消" enterkeyhint="done" :readonly="saving" :aria-invalid="Boolean(error)"
        :aria-describedby="error ? errorId : undefined" @input="error = ''" @keydown.enter.stop="saveOnEnter"
        @keydown.esc.stop.prevent="!saving && finish(true)" @blur="save(false)" />
      <span v-if="error" :id="errorId" class="gallery-inline-name__error" role="alert">{{ error }}</span>
    </template>
    <button v-else-if="editable" ref="startButton" type="button" class="gallery-inline-name__button cover-preview-button"
      :title="`${fileName} · 点击改名`" :disabled="disabled" @click.stop="start">{{ fileName }}</button>
    <span v-else class="gallery-inline-name__text" :title="fileName">{{ fileName }}</span>
  </span>
</template>

<style scoped>
.gallery-inline-name { display: block; min-width: 0; }
.gallery-inline-name :is(.gallery-inline-name__button, .gallery-inline-name__text) {
  display: block; width: 100%; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
}
.gallery-inline-name .gallery-inline-name__button {
  padding: 0; border: 0; background: transparent; color: inherit; font: inherit; text-align: start; cursor: text;
}
.gallery-inline-name__button:enabled:hover { color: var(--pdm-theme-accent); }
.gallery-inline-name :is(button, input):focus-visible { outline: 2px solid var(--pdm-theme-accent); outline-offset: -2px; }
.gallery-inline-name__input {
  box-sizing: border-box; width: 100%; min-width: 0; height: 28px; padding: 0 7px; border-radius: 8px;
  border: 1px solid var(--pdm-container-border, var(--pdm-border)); background: var(--pdm-field-bg); color: var(--pdm-text); font: inherit;
}
.gallery-inline-name__input[aria-invalid='true'] { border-color: var(--pdm-danger); }
.gallery-inline-name__error { display: block; color: var(--pdm-danger); font-size: 12px; font-weight: 400; line-height: 16px; white-space: normal; }
</style>
