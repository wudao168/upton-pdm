import { computed, shallowRef } from 'vue'
import type { UserNotification } from './types'

export const notificationRemindersManagePermission = 'notifications.reminders.manage'

export interface NotificationReminderRule {
  enabled: boolean
  messageTypes: string[]
}

interface NotificationReminderPreference {
  rowVersion: number
  rule: NotificationReminderRule | null
}

export interface NotificationReminderSettings {
  companyId: string
  messageTypes: { code: string; name: string }[]
  company: NotificationReminderPreference
  personal: NotificationReminderPreference
}

export interface NotificationInboxWithPopups {
  notifications: UserNotification[]
  popupNotificationIds: string[]
}

export function useNotificationPopups() {
  const queue = shallowRef<UserNotification[]>([])
  const seen = new Set<string>()
  let initialized = false

  function receive({ notifications, popupNotificationIds }: NotificationInboxWithPopups) {
    const eligible = new Set(popupNotificationIds)
    const visible = new Map(notifications.filter(message => eligible.has(message.id)).map(message => [message.id, message]))
    const pending: UserNotification[] = []
    for (const message of queue.value) {
      const current = visible.get(message.id)
      if (current) pending.push(current)
    }

    for (const message of [...visible.values()].reverse()) {
      if (initialized && !seen.has(message.id)) pending.push(message)
    }
    for (const message of notifications) seen.add(message.id)

    initialized = true
    queue.value = pending
  }

  function dismiss(id: string) {
    queue.value = queue.value.filter(message => message.id !== id)
  }

  function suppress(ids: string[]) {
    const displayed = new Set(ids)
    for (const id of displayed) seen.add(id)
    queue.value = queue.value.filter(message => !displayed.has(message.id))
  }

  function clear() {
    queue.value = []
  }

  function reset() {
    clear()
    seen.clear()
    initialized = false
  }

  return {
    active: computed(() => queue.value[0]),
    remaining: computed(() => Math.max(0, queue.value.length - 1)),
    receive,
    dismiss,
    suppress,
    clear,
    reset,
  }
}
