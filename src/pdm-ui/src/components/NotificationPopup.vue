<script setup lang="ts">
import { Bell, X } from '@lucide/vue'
import { onMounted, onUnmounted, ref } from 'vue'
import type { UserNotification } from '../types'

defineProps<{ notification: UserNotification; remaining: number }>()
const emit = defineEmits<{ open: []; dismiss: [] }>()
const card = ref<HTMLElement>()
const displayDurationMs = 8000
let timer: number | undefined

function pause() {
  if (timer !== undefined) window.clearTimeout(timer)
  timer = undefined
}

function resume() {
  pause()
  if (!card.value?.matches(':hover, :focus-within')) {
    timer = window.setTimeout(() => emit('dismiss'), displayDurationMs)
  }
}

onMounted(resume)
onUnmounted(pause)
</script>

<template>
  <Teleport to="body">
    <aside
      ref="card" class="pdm-notification-popup" aria-label="新消息提醒"
      @mouseenter="pause" @mouseleave="resume" @focusin="pause" @focusout="resume"
      @keydown.esc.stop="emit('dismiss')"
    >
      <Bell class="pdm-notification-popup__icon" :size="18" aria-hidden="true" />
      <div class="pdm-notification-popup__body">
        <div role="status">
          <strong>{{ notification.title }}</strong>
          <p v-if="notification.content">{{ notification.content }}</p>
        </div>
        <footer>
          <button type="button" class="pdm-secondary-action" @click="emit('open')">查看</button>
          <span v-if="remaining">另有 {{ remaining }} 条消息</span>
        </footer>
      </div>
      <button type="button" class="pdm-notification-popup__close" aria-label="关闭消息提醒" @click="emit('dismiss')">
        <X :size="16" aria-hidden="true" />
      </button>
    </aside>
  </Teleport>
</template>

<style scoped>
.pdm-notification-popup {
  position: fixed;
  z-index: 1980;
  inset-inline-end: max(16px, env(safe-area-inset-right));
  inset-block-end: max(16px, env(safe-area-inset-bottom));
  width: min(380px, calc(100vw - 32px));
  box-sizing: border-box;
  display: grid;
  grid-template-columns: auto minmax(0, 1fr) auto;
  align-items: start;
  gap: 12px;
  padding: 16px;
  border: 1px solid var(--pdm-border);
  border-radius: 16px;
  box-shadow: 0 8px 24px rgb(0 0 0 / 18%);
  background: var(--pdm-surface);
  color: var(--pdm-text);
}
.pdm-notification-popup__icon { color: var(--pdm-primary, currentColor); margin-block-start: 2px; }
.pdm-notification-popup__body strong { display: block; overflow-wrap: anywhere; }
.pdm-notification-popup__body p {
  margin: 4px 0 0;
  display: -webkit-box;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 3;
  overflow: hidden;
  overflow-wrap: anywhere;
  white-space: pre-line;
  color: var(--pdm-muted);
}
.pdm-notification-popup__body footer { display: flex; align-items: center; gap: 12px; margin-block-start: 10px; }
.pdm-notification-popup__body footer span { color: var(--pdm-muted); }
.pdm-notification-popup__close {
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  padding: 0;
  border: 0;
  border-radius: 999px;
  background: transparent;
  color: var(--pdm-muted);
  cursor: pointer;
}
.pdm-notification-popup__close:hover { color: var(--pdm-text); background: var(--pdm-bg); }
</style>
