<script setup lang="ts">
import type { NotificationPopupItem } from '../notificationReminders'
import icons from '../notificationIcons.json'

function notificationIcon(message: NotificationPopupItem) {
  const category = message.category ?? ''
  if (category === 'ReleaseDepartment' && !/^release-notice:[0-9a-f]{32}:(Published|Changed)$/i.test(message.sourceKey))
    return icons[icons.length - 1]
  return icons.find(icon => icon.categories.includes(category))
    ?? icons.find(icon => icon.categories.some(key => key.endsWith('*') && category.startsWith(key.slice(0, -1))))
    ?? icons[icons.length - 1]
}

defineProps<{ notifications: NotificationPopupItem[]; closingIds?: string[]; failedCloseId?: string }>()
const emit = defineEmits<{ open: [notification: NotificationPopupItem]; dismiss: [id: string] }>()
const requirement = (notification: NotificationPopupItem) => notification.popup?.requirement ?? notification.content
</script>

<template>
  <Teleport to="body">
    <section class="pdm-notification-popups" role="complementary" aria-label="新消息提醒">
      <article
        v-for="message in notifications" :key="message.id" class="pdm-notification-popup"
        :class="{ 'pdm-notification-popup--important': message.popup?.important }"
        :aria-label="message.popup?.title ?? message.title"
      >
        <header class="pdm-notification-popup__header">
          <strong class="pdm-notification-popup__title">{{ message.popup?.title ?? message.title }}</strong>
          <span v-if="message.popup?.important" class="pdm-notification-popup__important">重要</span>
          <span v-if="message.resolvedAt || message.readAt" class="pdm-notification-popup__status">{{ message.resolvedAt ? '已处理' : '已读' }}</span>
          <span class="pdm-notification-popup__icon" role="img" :aria-label="notificationIcon(message).name"
            :title="notificationIcon(message).name" :data-tone="notificationIcon(message).tone">
            <svg width="26" height="26" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"
                 stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
              <path :d="notificationIcon(message).path"/>
            </svg>
          </span>
        </header>
        <div class="pdm-notification-popup__body">
          <p
            v-if="message.popup?.emphasis || requirement(message)" class="pdm-notification-popup__requirement"
            :title="[message.popup?.emphasis, requirement(message)].filter(Boolean).join(' ')"
          >
            <strong v-if="message.popup?.emphasis">{{ message.popup.emphasis }}</strong>
            <span v-if="requirement(message)">{{ requirement(message) }}</span>
          </p>
          <dl v-if="message.popup?.fields.length" class="pdm-notification-popup__fields">
            <div v-for="field in message.popup.fields" :key="field.label">
              <dt>{{ field.label }}</dt>
              <dd :title="field.value">{{ field.value }}</dd>
            </div>
          </dl>
        </div>
        <p v-if="failedCloseId === message.id" role="alert" class="pdm-notification-popup__error">关闭提醒失败，请重试。</p>
        <footer>
          <button type="button" class="pdm-secondary-action" data-pdm-button-size="default" aria-label="关闭提醒" :disabled="closingIds?.includes(message.id)" @click="emit('dismiss', message.id)">关闭</button>
          <button type="button" class="pdm-secondary-action" data-pdm-button-size="default" data-pdm-primary :aria-label="message.popup?.viewLabel ?? '查看详情'" @click="emit('open', message)">查看</button>
        </footer>
      </article>
    </section>
  </Teleport>
</template>

<style src="../styles/notification-popup-surface.css"></style>

<style scoped>
.pdm-notification-popups {
  --popup-shadow-space: 12px;
  --popup-inset: calc(16px - var(--popup-shadow-space));
  position: fixed;
  z-index: 2500;
  inset-inline-end: max(var(--popup-inset), calc(env(safe-area-inset-right) - var(--popup-shadow-space)));
  inset-block-end: max(var(--popup-inset), calc(env(safe-area-inset-bottom) - var(--popup-shadow-space)));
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
  color: var(--pdm-text);
}
.pdm-notification-popup__header { display: flex; align-items: start; gap: 8px; }
.pdm-notification-popup__important, .pdm-notification-popup__status { flex: 0 0 auto; padding-block: 2px; }
.pdm-notification-popup__status { color: var(--pdm-muted); }
.pdm-notification-popup__important { color: var(--pdm-orange); }
.pdm-notification-popup__body { display: grid; min-width: 0; }
.pdm-notification-popup__title { flex: 1; }
.pdm-notification-popup__title,
.pdm-notification-popup__requirement {
  margin: 0;
  overflow-wrap: anywhere;
  white-space: pre-line;
}
.pdm-notification-popup__requirement strong { display: block; }
.pdm-notification-popup__fields { margin: 0; display: grid; }
.pdm-notification-popup__fields > div { display: grid; gap: 8px; }
.pdm-notification-popup__fields dt { color: var(--pdm-muted); }
.pdm-notification-popup__fields dd {
  margin: 0;
  overflow-wrap: anywhere;
}
.pdm-notification-popup__error { margin: 0; color: var(--pdm-danger); }
</style>
