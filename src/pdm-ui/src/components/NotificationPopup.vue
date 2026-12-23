<script setup lang="ts">
import { Bell, X } from '@lucide/vue'
import { onMounted, onUnmounted, ref, watch } from 'vue'
import type { NotificationPopupItem } from '../notificationReminders'

const props = defineProps<{ notifications: NotificationPopupItem[] }>()
const emit = defineEmits<{ open: [notification: NotificationPopupItem]; dismiss: [id: string] }>()
const region = ref<HTMLElement>()
const requirement = (notification: NotificationPopupItem) => notification.popup?.requirement ?? notification.content
const displayDurationMs = 8000
let timer: number | undefined

function pause() {
  if (timer !== undefined) window.clearTimeout(timer)
  timer = undefined
}

function resume() {
  pause()
  const [notification] = props.notifications
  if (props.notifications.length === 1 && notification && !region.value?.matches(':hover, :focus-within')) {
    timer = window.setTimeout(() => emit('dismiss', notification.id), displayDurationMs)
  }
}

watch(() => props.notifications.length === 1 ? props.notifications[0]?.id : undefined, resume, { flush: 'post' })
onMounted(resume)
onUnmounted(pause)
</script>

<template>
  <Teleport to="body">
    <section
      ref="region" class="pdm-notification-popups" role="complementary" aria-label="新消息提醒"
      @mouseenter="pause" @mouseleave="resume" @focusin="pause" @focusout="resume"
    >
      <article
        v-for="message in notifications" :key="message.id" class="pdm-notification-popup"
        :class="{ 'pdm-notification-popup--important': message.popup?.important }"
        :aria-label="message.popup?.title ?? message.title" @keydown.esc.stop="emit('dismiss', message.id)"
      >
        <header class="pdm-notification-popup__header">
          <span class="pdm-notification-popup__source">
            <span class="pdm-notification-popup__icon"><Bell :size="15" aria-hidden="true" /></span>
            UPLM
          </span>
          <button type="button" class="pdm-notification-popup__close" aria-label="关闭消息提醒" @click="emit('dismiss', message.id)">
            <X :size="16" aria-hidden="true" />
          </button>
        </header>
        <div class="pdm-notification-popup__body" role="status">
          <strong class="pdm-notification-popup__title">{{ message.popup?.title ?? message.title }}</strong>
          <p
            v-if="message.popup?.emphasis || requirement(message)" class="pdm-notification-popup__requirement"
            :title="[message.popup?.emphasis, requirement(message)].filter(Boolean).join(' ')"
          >
            <strong v-if="message.popup?.emphasis">{{ message.popup.emphasis }}</strong>{{ message.popup?.emphasis && requirement(message) ? ' ' : '' }}{{ requirement(message) }}
          </p>
          <dl v-if="message.popup?.fields.length" class="pdm-notification-popup__fields">
            <div v-for="field in message.popup.fields" :key="field.label">
              <dt>{{ field.label }}</dt>
              <dd :title="field.value">{{ field.value }}</dd>
            </div>
          </dl>
        </div>
        <footer>
          <button type="button" class="pdm-secondary-action" @click="emit('open', message)">{{ message.popup?.viewLabel ?? '查看' }}</button>
        </footer>
      </article>
    </section>
  </Teleport>
</template>

<style scoped>
.pdm-notification-popups {
  --popup-shadow-space: 12px;
  --popup-inset: calc(16px - var(--popup-shadow-space));
  position: fixed;
  z-index: 1980;
  inset-inline-end: max(var(--popup-inset), calc(env(safe-area-inset-right) - var(--popup-shadow-space)));
  inset-block-end: max(var(--popup-inset), calc(env(safe-area-inset-bottom) - var(--popup-shadow-space)));
  width: min(404px, calc(100% - 2 * var(--popup-inset)));
  max-height: calc(100dvh - var(--popup-inset) - max(var(--popup-inset), env(safe-area-inset-top)));
  padding: var(--popup-shadow-space);
  box-sizing: border-box;
  overflow-y: auto;
  overscroll-behavior-y: contain;
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.pdm-notification-popup {
  flex: 0 0 auto;
  min-width: 0;
  display: grid;
  gap: 8px;
  color: var(--pdm-text);
  font-size: var(--pdm-font-size-body);
}
.pdm-notification-popup__header,
.pdm-notification-popup__source { display: flex; align-items: center; gap: 8px; }
.pdm-notification-popup__header { justify-content: space-between; }
.pdm-notification-popup__source { font-weight: 650; }
.pdm-notification-popup__icon {
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  border-radius: 50%;
  background: color-mix(in srgb, var(--pdm-primary) 12%, var(--pdm-surface));
  color: var(--pdm-primary);
}
.pdm-notification-popup--important .pdm-notification-popup__icon {
  background: var(--pdm-orange-soft);
  color: var(--pdm-orange);
}
.pdm-notification-popup__body { display: grid; min-width: 0; gap: 8px; }
.pdm-notification-popup__title { font-size: 14px; line-height: 20px; }
.pdm-notification-popup__title,
.pdm-notification-popup__requirement {
  margin: 0;
  display: -webkit-box;
  -webkit-box-orient: vertical;
  -webkit-line-clamp: 3;
  overflow: hidden;
  overflow-wrap: anywhere;
  white-space: pre-line;
}
.pdm-notification-popup--important .pdm-notification-popup__requirement {
  padding: 7px 10px;
  border-radius: 8px;
  background: var(--pdm-orange-soft);
  line-height: 18px;
  -webkit-line-clamp: unset;
  max-height: 68px;
  overflow: auto;
}
.pdm-notification-popup--important .pdm-notification-popup__requirement strong { margin-inline-end: 4px; }
.pdm-notification-popup__fields { margin: 0; display: grid; gap: 4px; }
.pdm-notification-popup__fields > div { display: grid; grid-template-columns: 48px minmax(0, 1fr); gap: 8px; }
.pdm-notification-popup__fields dt { color: var(--pdm-muted); }
.pdm-notification-popup__fields dd {
  margin: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.pdm-notification-popup footer button { width: 80px; height: 28px; }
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
