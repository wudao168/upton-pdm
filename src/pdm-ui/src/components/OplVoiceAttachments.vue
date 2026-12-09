<script setup lang="ts">
import { nextTick, onBeforeUnmount, ref, watch } from 'vue'
import type { OplAttachment } from '../projectOpl'

const props = defineProps<{
  files: Array<OplAttachment & { mime: string }>
  load: (file: OplAttachment) => Promise<Blob>
  active: boolean
}>()

const selected = ref<{ id: string; url: string }>()
const loadingId = ref('')
const playing = ref(false)
const error = ref('')
let player: HTMLAudioElement | undefined
let request = 0

function setPlayer(element: unknown) {
  player = element instanceof HTMLAudioElement ? element : undefined
}

function release() {
  request++
  if (player && !player.paused) player.pause()
  if (selected.value) URL.revokeObjectURL(selected.value.url)
  selected.value = undefined
  loadingId.value = ''
  playing.value = false
  error.value = ''
}

async function start(audio: HTMLAudioElement) {
  error.value = ''
  try { await audio.play() }
  catch (cause) {
    if (player !== audio || !props.active) return
    error.value = cause instanceof DOMException && cause.name === 'NotAllowedError'
      ? '请点击播放器内的播放键。' : '录音播放失败，请重试或检查文件格式。'
  }
}

async function toggle(file: OplAttachment & { mime: string }) {
  if (!props.active || loadingId.value === file.id) return
  if (selected.value?.id === file.id && player) {
    if (player.paused) await start(player)
    else player.pause()
    return
  }
  release()
  const current = request
  loadingId.value = file.id
  try {
    const audio = await props.load(file)
    if (current !== request) return
    selected.value = { id: file.id, url: URL.createObjectURL(new Blob([audio], { type: file.mime })) }
    await nextTick()
    if (current === request && player) await start(player)
  } catch (cause) {
    if (current === request) error.value = cause instanceof Error && /[\u3400-\u9fff]/.test(cause.message)
      ? cause.message : '录音读取失败，请检查网络后重试。'
  } finally {
    if (current === request) loadingId.value = ''
  }
}

watch(() => props.active, active => { if (!active) release() })
watch(() => props.files, files => {
  const inUse = loadingId.value || selected.value?.id
  if (inUse && !files.some(file => file.id === inUse)) release()
})
onBeforeUnmount(release)
</script>

<template>
  <section v-if="files.length" class="opl-voice" aria-label="语音内容">
    <strong>语音内容</strong>
    <ul>
      <li v-for="file in files" :key="file.id">
        <span class="opl-voice__file" :title="file.name">{{ file.name }}</span>
        <button type="button" class="pdm-secondary-action" :disabled="loadingId === file.id"
          :aria-label="`${playing && selected?.id === file.id ? '暂停' : '播放'}录音 ${file.name}`" @click="toggle(file)">
          {{ loadingId === file.id ? '加载中…' : playing && selected?.id === file.id ? '暂停' : '播放' }}
        </button>
        <audio v-if="selected?.id === file.id" :ref="setPlayer" :src="selected.url" controls preload="none"
          :aria-label="`回听录音 ${file.name}`" @play="playing = true" @pause="playing = false" @ended="playing = false" />
      </li>
    </ul>
    <p v-if="error" class="opl-voice__error" role="alert">{{ error }}</p>
  </section>
</template>

<style scoped>
.opl-voice { width: 100%; min-width: 0; display: grid; gap: 4px; padding-block: 4px; line-height: 1.4; }
.opl-voice ul { margin: 0; padding: 0; list-style: none; display: grid; gap: 4px; }
.opl-voice li { display: grid; grid-template-columns: minmax(0, 1fr) auto; align-items: center; gap: 4px 8px; }
.opl-voice__file { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.opl-voice audio { grid-column: 1 / -1; width: 100%; height: 34px; }
.opl-voice__error { margin: 0; color: var(--pdm-danger); }
</style>
