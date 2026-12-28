import { readPlmStorage } from './plmStorage'
import { inject, ref, watch, type InjectionKey, type Ref } from 'vue'

export const pagePreferenceScopeKey: InjectionKey<Readonly<Ref<string>>> = Symbol('page-preference-scope')

export function readPagePreference(key: string): string | null {
  for (const storage of [() => window.sessionStorage, () => window.localStorage]) {
    try { const value = readPlmStorage(storage(), key); if (value !== null) return value } catch { /* 尝试下一种可用存储。 */ }
  }
  return null
}
export function writePagePreference(key: string, value: string) {
  for (const storage of [() => window.sessionStorage, () => window.localStorage]) {
    try { storage().setItem(key, value) } catch { /* 不阻断页面切换。 */ }
  }
}

/** 只保存页面选择，不保存表单草稿；不同账号和公司分别记忆。 */
export function rememberedTab<T extends string>(name: string, initial: T, allowed: readonly T[]): Ref<T> {
  return rememberedSelection('upton-plm-page-tab:v1', name, initial, allowed)
}

export function rememberedPageSize(name: string, initial: number, allowed: readonly number[]): Ref<number> {
  return rememberedSelection('upton-plm-page-size:v1', name, initial, allowed)
}

function rememberedSelection<T extends string | number>(prefix: string, name: string, initial: T, allowed: readonly T[]): Ref<T> {
  const value = ref(initial) as Ref<T>
  const scope = inject(pagePreferenceScopeKey, undefined)
  if (!scope) return value
  const key = () => `${prefix}:${scope.value}:${name}`
  watch(scope, () => {
    const saved = readPagePreference(key())
    value.value = allowed.find(option => String(option) === saved) ?? initial
  }, { immediate: true, flush: 'sync' })
  watch(value, selected => {
    try { if (JSON.parse(scope.value)[0]) writePagePreference(key(), String(selected)) } catch { /* 无效范围仍使用默认选择。 */ }
  }, { flush: 'sync' })
  return value
}
