import { computed, inject, type InjectionKey } from 'vue'
import type { PdmUser } from './types'

export type UserDisplayNameResolver = (username?: string | null, emptyText?: string) => string

export const userDisplayNameKey: InjectionKey<UserDisplayNameResolver> = Symbol('userDisplayName')

const accountOrder = new Intl.Collator(undefined, { sensitivity: 'accent' })

function formatName(user: PdmUser | undefined, username: string) {
  const name = user?.displayName?.trim()
  return name && name.toLowerCase() !== username.toLowerCase() ? name : '姓名待补充'
}

export function resolveUserDisplayName(users: readonly PdmUser[], username?: string | null, emptyText = '—') {
  const normalized = username?.trim()
  if (!normalized) return emptyText
  return formatName(users.find(user => accountOrder.compare(user.username, normalized) === 0), normalized)
}

export function useDirectoryDisplayName(users: () => readonly PdmUser[]): UserDisplayNameResolver {
  const directory = computed(() => [...users()].sort((a, b) => accountOrder.compare(a.username, b.username)))
  return (username, emptyText = '—') => {
    const normalized = username?.trim()
    if (!normalized) return emptyText
    const sorted = directory.value
    // 稳定排序后取第一个等价账号，保留合并目录原有的优先级。
    let low = 0, high = sorted.length
    while (low < high) {
      const mid = Math.floor((low + high) / 2)
      if (accountOrder.compare(sorted[mid]!.username, normalized) < 0) low = mid + 1
      else high = mid
    }
    const user = sorted[low]
    return formatName(user && accountOrder.compare(user.username, normalized) === 0 ? user : undefined, normalized)
  }
}

export function useUserDisplayName() {
  return inject(userDisplayNameKey, (username, emptyText = '—') => resolveUserDisplayName([], username, emptyText))
}
