import type { UserNotification } from './types'

export interface StockAlertGroup {
  day: string
  latestAt: string
  materialCount: number
  unreadCount: number
}

export const isStockAlert = (notice: UserNotification) =>
  notice.category === 'stocked-material' && notice.sourceKey.startsWith('stocked-low:')

export const stockAlertDay = (createdAt: string) => new Date(Date.parse(createdAt) + 8 * 3_600_000).toISOString().slice(0, 10)

export function stockAlertMaterialKey(notice: UserNotification) {
  const separator = notice.content.indexOf(' · ')
  return (separator > 0 ? notice.content.slice(0, separator).trim() : '') || notice.sourceKey
}

export function stockAlertMaterials(notifications: UserNotification[]) {
  const materials = new Map<string, { key: string; notifications: UserNotification[]; unread: boolean }>()
  // The endpoint orders by creation time and then by ID.
  for (const notice of notifications) {
    const key = stockAlertMaterialKey(notice)
    const normalized = key.toLowerCase()
    const existing = materials.get(normalized)
    if (existing) {
      existing.notifications.push(notice)
      existing.unread ||= !notice.readAt
    } else materials.set(normalized, { key, notifications: [notice], unread: !notice.readAt })
  }
  return [...materials.values()]
}

export function updateStockAlertGroups(groups: StockAlertGroup[] | null, day: string, notices: UserNotification[]) {
  if (!groups || !notices.length) return groups
  const materials = stockAlertMaterials(notices)
  const updated = { day, latestAt: notices[0].createdAt, materialCount: materials.length, unreadCount: materials.filter(material => material.unread).length }
  return groups.map(group => group.day === day ? updated : group)
}

export function stockAlertFields(notice: UserNotification) {
  const match = /^(.+?) · (.+?)：现存量([^，]+)，安全库存量([^，]+)，缺口([^，]+)/s.exec(notice.content)
  return match ? { code: match[1], name: match[2], stock: match[3], safety: match[4], gap: match[5] } : null
}
