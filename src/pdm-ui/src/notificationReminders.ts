import { computed, shallowRef } from 'vue'
import type { UserNotification } from './types'
import { isPlanDeadlineReminder, type PlanTodoGroup } from './taskNotifications'
import type { StockAlertGroup } from './stockAlertNotifications'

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
  popupDetails?: NotificationPopupDetails[] | null
  planTodos?: PlanTodoGroup[] | null
  stockAlertGroups?: StockAlertGroup[] | null
}

export interface NotificationPopupDetails {
  notificationId: string
  title: string
  important: boolean
  emphasis?: string | null
  requirement?: string | null
  fields: { label: string; value: string }[]
  viewLabel: string
}

export type NotificationPopupItem = UserNotification & { popup?: NotificationPopupDetails }

export function useNotificationPopups() {
  const displayed = shallowRef<NotificationPopupItem[]>([])
  const seen = new Set<string>()
  let initialized = false

  function receive({ notifications, popupNotificationIds, popupDetails }: NotificationInboxWithPopups) {
    const eligible = new Set(popupNotificationIds)
    const details = new Map((popupDetails ?? []).map(detail => [detail.notificationId, detail]))
    const visible = new Map<string, NotificationPopupItem>()
    for (const message of notifications) {
      if (!eligible.has(message.id) || isPlanDeadlineReminder(message)
        || (message.workKind && !['BomUnreleased', 'EditLockHandoff', 'ReleaseApprovalRejected', 'DrawingReviewChangesRequested', 'ReleaseDrawingChangesRequested'].includes(message.category))) continue
      const popup = details.get(message.id)
      visible.set(message.id, popup ? { ...message, popup } : message)
    }
    const next: NotificationPopupItem[] = []
    for (const message of displayed.value) {
      const current = visible.get(message.id)
      if (current) next.push(current)
    }

    // 待发布清单按项目和工作日生成。首次登录也展示当天未看过的提醒。
    if (initialized || visible.size) {
      // Use the server's order in this batch and keep the old arrival order for messages without details.
      const orderedIds = new Set([...details.keys(), ...[...visible.keys()].reverse()])
      for (const id of orderedIds) {
        const message = visible.get(id)
        if (!message || seen.has(id)) continue
        if (message.category === 'BomUnreleased') {
          try {
            const key = 'uplm.bom-reminder.' + message.projectId + '.' + message.recipient
            if (localStorage.getItem(key) === id) continue
            localStorage.setItem(key, id)
          } catch { /* 浏览器不支持存储时，在当前会话内去重。 */ }
        } else if (!initialized) continue
        next.push(message)
      }
    }
    for (const message of notifications) if (!message.category.startsWith('BomUnreleased') || visible.has(message.id)) seen.add(message.id)

    initialized = true
    displayed.value = next.sort((a, b) => Number(b.popup?.important === true) - Number(a.popup?.important === true))
  }

  function dismiss(id: string) {
    displayed.value = displayed.value.filter(message => message.id !== id)
  }

  function suppress(ids: string[]) {
    const handled = new Set(ids)
    for (const id of handled) seen.add(id)
    displayed.value = displayed.value.filter(message => !handled.has(message.id))
  }

  function clear() {
    displayed.value = []
  }

  function reset() {
    clear()
    seen.clear()
    initialized = false
  }

  return {
    messages: computed(() => displayed.value),
    receive,
    dismiss,
    suppress,
    clear,
    reset,
  }
}
