import { describe, expect, it } from 'vitest'
import { useNotificationPopups } from '../src/notificationReminders'
import type { UserNotification } from '../src/types'

const notice = (id: string): UserNotification => ({
  id, recipient: 'test-user', category: 'ReleaseApprovalPending', title: id, content: '待审',
  sourceKey: id, createdAt: '2026-12-23T02:00:00Z',
})

describe('notification popups', () => {
  it('uses the first result as a baseline and shows only newly eligible IDs in order', () => {
    const popups = useNotificationPopups()
    const previous = notice('previous')
    const first = notice('first')
    const second = notice('second')
    const muted = notice('muted')
    popups.receive({ notifications: [previous], popupNotificationIds: [previous.id] })
    expect(popups.active.value).toBeUndefined()

    const notifications = [muted, second, first, previous]
    popups.receive({ notifications, popupNotificationIds: [second.id, first.id, previous.id] })
    expect(popups.active.value).toBe(first)
    expect(popups.remaining.value).toBe(1)
    popups.dismiss(first.id)
    expect(first.readAt).toBeUndefined()
    expect(popups.active.value).toBe(second)

    // Changing settings or refreshing does not replay observed messages.
    popups.receive({ notifications, popupNotificationIds: notifications.map(message => message.id) })
    expect(popups.active.value).toBe(second)
    expect(popups.remaining.value).toBe(0)
    popups.receive({ notifications, popupNotificationIds: [] })
    expect(popups.active.value).toBeUndefined()
  })

  it('starts a fresh baseline after switching accounts or companies', () => {
    const popups = useNotificationPopups()
    popups.receive({ notifications: [], popupNotificationIds: [] })
    const firstCompany = notice('first-company')
    popups.receive({ notifications: [firstCompany], popupNotificationIds: [firstCompany.id] })
    expect(popups.active.value).toBe(firstCompany)
    popups.reset()
    const secondCompany = notice('second-company')
    popups.receive({ notifications: [secondCompany], popupNotificationIds: [secondCompany.id] })
    expect(popups.active.value).toBeUndefined()
  })

  it('does not replay messages already shown by the minimized desktop client', () => {
    const popups = useNotificationPopups()
    const shownOnDesktop = notice('shown-on-desktop')
    const next = notice('next')
    popups.receive({ notifications: [], popupNotificationIds: [] })
    popups.suppress([shownOnDesktop.id])
    popups.receive({ notifications: [next, shownOnDesktop], popupNotificationIds: [next.id, shownOnDesktop.id] })
    expect(popups.active.value).toBe(next)
    expect(popups.remaining.value).toBe(0)
  })
})
