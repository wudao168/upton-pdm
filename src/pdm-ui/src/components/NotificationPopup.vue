<script setup lang="ts">
import { Bell } from '@lucide/vue'
import type { NotificationPopupItem } from '../notificationReminders'

defineProps<{ notifications: NotificationPopupItem[]; closingIds?: string[]; failedCloseId?: string }>()
const emit = defineEmits<{ open: [notification: NotificationPopupItem]; dismiss: [id: string] }>()
const requirement = (notification: NotificationPopupItem) => notification.popup?.requirement ?? notification.content
</script>

<template>
  <Teleport to="body">
    <section class="pdm-notification-popups" role="complementary" aria-label="新消息提醒">
      <header class="pdm-notification-popups__heading">
        <Bell :size="17" aria-hidden="true" />
        <strong>UPLM 消息提醒</strong>
        <span role="status">{{ notifications.length }} 条待关闭</span>
      </header>
      <article
        v-for="message in notifications" :key="message.id" class="pdm-notification-popup"
        :class="{ 'pdm-notification-popup--important': message.popup?.important }"
        :aria-label="message.popup?.title ?? message.title"
      >
        <header class="pdm-notification-popup__header">
          <strong class="pdm-notification-popup__title">{{ message.popup?.title ?? message.title }}</strong>
          <span v-if="message.popup?.important" class="pdm-notification-popup__important">重要</span>
          <span v-if="message.resolvedAt || message.readAt" class="pdm-notification-popup__status">{{ message.resolvedAt ? '已处理' : '已读' }}</span>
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
          <button type="button" class="pdm-secondary-action" data-pdm-primary @click="emit('open', message)">{{ message.popup?.viewLabel ?? '查看详情' }}</button>
          <button type="button" class="pdm-secondary-action" :disabled="closingIds?.includes(message.id)" @click="emit('dismiss', message.id)">关闭提醒</button>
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
  z-index: 2500;
  inset-inline-end: max(var(--popup-inset), calc(env(safe-area-inset-right) - var(--popup-shadow-space)));
  inset-block-end: max(var(--popup-inset), calc(env(safe-area-inset-bottom) - var(--popup-shadow-space)));
  width: min(444px, calc(100% - 2 * var(--popup-inset)));
  max-height: calc(100dvh - var(--popup-inset) - max(var(--popup-inset), env(safe-area-inset-top)));
  padding: var(--popup-shadow-space);
  box-sizing: border-box;
  overflow-y: auto;
  overscroll-behavior-y: contain;
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.pdm-notification-popups__heading {
  position: sticky;
  top: 0;
  z-index: 1;
  flex: 0 0 auto;
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 9px 14px;
  border-radius: 20px;
  background: #047857;
  color: #fff;
  font-size: 14px;
}
.pdm-notification-popups__heading span { margin-inline-start: auto; font-size: 12px; }
.pdm-notification-popup {
  flex: 0 0 auto;
  position: relative;
  min-width: 0;
  display: grid;
  gap: 8px;
  color: var(--pdm-text);
  font-size: var(--pdm-font-size-body);
}
.pdm-notification-popup::before {
  content: '';
  position: absolute;
  inset-block: 16px;
  inset-inline-start: 0;
  width: 4px;
  border-radius: 999px;
  background: var(--pdm-theme-accent);
}
.pdm-notification-popup--important::before { background: var(--pdm-warning-highlight); }
.pdm-notification-popup__header { display: flex; align-items: start; gap: 8px; }
.pdm-notification-popup__important, .pdm-notification-popup__status { flex: 0 0 auto; border-radius: 999px; padding: 2px 6px; font-size: 11px; }
.pdm-notification-popup__status { background: var(--pdm-selection-bg); }
.pdm-notification-popup__important {
  background: var(--pdm-orange-soft);
  color: var(--pdm-orange);
}
.pdm-notification-popup__body { display: grid; min-width: 0; gap: 8px; }
.pdm-notification-popup__title { flex: 1; font-size: 16px; line-height: 22px; }
.pdm-notification-popup__title,
.pdm-notification-popup__requirement {
  margin: 0;
  overflow-wrap: anywhere;
  white-space: pre-line;
}
.pdm-notification-popup--important .pdm-notification-popup__requirement {
  padding: 7px 10px;
  border-radius: 8px;
  background: var(--pdm-orange-soft);
  line-height: 18px;
}
.pdm-notification-popup__requirement strong { display: block; }
.pdm-notification-popup__fields { margin: 0; display: grid; gap: 4px; }
.pdm-notification-popup__fields > div { display: grid; grid-template-columns: 48px minmax(0, 1fr); gap: 8px; }
.pdm-notification-popup__fields dt { color: var(--pdm-muted); }
.pdm-notification-popup__fields dd {
  margin: 0;
  overflow-wrap: anywhere;
}
.pdm-notification-popup footer { display: flex; flex-wrap: wrap; gap: 5px; }
.pdm-notification-popup footer button { width: 80px; height: 28px; }
.pdm-notification-popup__error { margin: 0; color: var(--pdm-danger); }
</style>
