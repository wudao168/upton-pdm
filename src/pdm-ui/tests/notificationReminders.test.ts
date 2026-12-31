import { mount } from '@vue/test-utils'
import { describe, expect, it, vi } from 'vitest'
import NotificationPopup from '../src/components/NotificationPopup.vue'
import { useNotificationPopups } from '../src/notificationReminders'
import type { UserNotification } from '../src/types'

const notice = (id: string): UserNotification => ({
  id, recipient: 'test-user', category: 'ReleaseApprovalPending', title: id, content: '待审',
  sourceKey: id, createdAt: '2026-12-23T02:00:00Z',
})

describe('notification popups', () => {
  it('restores the server popup list after reload and retains read and resolved items', () => {
    const active = { ...notice('active'), readAt: '2026-12-23T02:05:00Z', resolvedAt: '2026-12-23T02:10:00Z' }
    const snapshot = { notifications: [], popupNotificationIds: [active.id], activePopupNotifications: [active] }
    const popups = useNotificationPopups()
    popups.receive(snapshot)
    expect(popups.messages.value[0]).toMatchObject(active)
    popups.markRead()
    expect(popups.messages.value).toHaveLength(1)
    popups.dismiss(active.id)
    popups.receive(snapshot)
    expect(popups.messages.value).toHaveLength(0)
    const reloaded = useNotificationPopups()
    reloaded.receive({ ...snapshot, popupNotificationIds: [], activePopupNotifications: [] })
    expect(reloaded.messages.value).toHaveLength(0)
  })
  it('uses the first result as a baseline and shows only newly eligible IDs in order', () => {
    const popups = useNotificationPopups()
    const previous = notice('previous')
    const first = notice('first')
    const second = notice('second')
    const muted = notice('muted')
    popups.receive({ notifications: [previous], popupNotificationIds: [previous.id] })
    expect(popups.messages.value).toEqual([])

    const notifications = [muted, second, first, previous]
    popups.receive({ notifications, popupNotificationIds: [second.id, first.id, previous.id] })
    expect(popups.messages.value).toEqual([first, second])
    popups.dismiss(first.id)
    expect(first.readAt).toBeUndefined()
    expect(popups.messages.value).toEqual([second])

    // Changing settings or refreshing does not replay observed messages.
    popups.receive({ notifications, popupNotificationIds: notifications.map(message => message.id) })
    expect(popups.messages.value).toEqual([second])
    popups.receive({ notifications, popupNotificationIds: [] })
    expect(popups.messages.value).toEqual([])
  })

  it('starts a fresh baseline after switching accounts or companies', () => {
    const popups = useNotificationPopups()
    popups.receive({ notifications: [], popupNotificationIds: [] })
    const firstCompany = notice('first-company')
    popups.receive({ notifications: [firstCompany], popupNotificationIds: [firstCompany.id] })
    expect(popups.messages.value).toEqual([firstCompany])
    popups.reset()
    const secondCompany = notice('second-company')
    popups.receive({ notifications: [secondCompany], popupNotificationIds: [secondCompany.id] })
    expect(popups.messages.value).toEqual([])
  })

  it('shows new messages alongside existing ones and keeps important messages on top', () => {
    const popups = useNotificationPopups()
    popups.receive({ notifications: [], popupNotificationIds: [] })
    const active = notice('active')
    popups.receive({ notifications: [active], popupNotificationIds: [active.id] })
    const urgent = notice('handoff')
    const approval = notice('approval')
    const detail = {
      notificationId: urgent.id, title: '图档交接', important: true,
      emphasis: '5 分钟内', requirement: '获取最新版本并编辑',
      fields: [{ label: '图档', value: 'P100.SLDPRT' }], viewLabel: '查看图档',
    }

    popups.receive({
      notifications: [urgent, approval, active], popupNotificationIds: [urgent.id, approval.id, active.id],
      popupDetails: [detail],
    })
    expect(popups.messages.value).toEqual([{ ...urgent, popup: detail }, active, approval])
    popups.dismiss(urgent.id)
    expect(popups.messages.value).toEqual([active, approval])
  })

  it('does not replay messages already shown by the minimized desktop client', () => {
    const popups = useNotificationPopups()
    const shownOnDesktop = notice('shown-on-desktop')
    const next = notice('next')
    popups.receive({ notifications: [], popupNotificationIds: [] })
    popups.suppress([shownOnDesktop.id])
    popups.receive({ notifications: [next, shownOnDesktop], popupNotificationIds: [next.id, shownOnDesktop.id] })
    expect(popups.messages.value).toEqual([next])
  })

  it('renders every card and waits for the user when several messages are shown', async () => {
    const first = { ...notice('first'), title: '图档交接' }
    const second = { ...notice('second'), title: '发布待审' }
    vi.useFakeTimers()
    const wrapper = mount(NotificationPopup, {
      props: { notifications: [first, second] },
      global: { stubs: { Teleport: true } },
    })
    try {
      expect(wrapper.findAll('article').map(card => card.attributes('aria-label'))).toEqual(['图档交接', '发布待审'])
      await vi.advanceTimersByTimeAsync(9000)
      expect(wrapper.emitted('dismiss')).toBeUndefined()

      const buttons = wrapper.findAll('article')[1].findAll('footer button')
      expect(buttons.map(button => button.text())).toEqual(['关闭', '查看'])
      await buttons[1].trigger('click')
      expect(wrapper.emitted('open')).toEqual([[second]])
      await wrapper.setProps({ notifications: [first] })
      await vi.advanceTimersByTimeAsync(16000)
      await wrapper.get('article').trigger('keydown.esc')
      expect(wrapper.emitted('dismiss')).toBeUndefined()
      await wrapper.get('footer button:first-child').trigger('click')
      expect(wrapper.emitted('dismiss')).toEqual([[first.id]])
    } finally {
      wrapper.unmount()
      vi.useRealTimers()
    }
  })
})
