import { computed, inject, provide, ref, watch, type ComputedRef, type InjectionKey } from 'vue'
import { pagePreferenceScopeKey, readPagePreference, writePagePreference } from './pagePreference'
import { isUncategorized } from './standardLibraryCategories'
import type { StandardLibraryCategory } from './types'

type StandardCategoryView = 'standard-library' | 'stocked-materials' | 'material-relations' | 'engineering-kits'

export const standardCategoryBranchPreferenceKey: InjectionKey<ComputedRef<string>> = Symbol('standard-category-branches')

export function useRememberedStandardCategory(view: StandardCategoryView) {
  const scope = inject(pagePreferenceScopeKey, undefined)
  const key = computed(() => {
    try {
      if (scope?.value && JSON.parse(scope.value)[0]) return `upton-plm-category-navigation:v1:${scope.value}:${view}`
    } catch { /* 无有效账号范围时只记忆当前页面。 */ }
    return ''
  })
  const selected = ref('')
  watch(key, value => { selected.value = value ? readPagePreference(value + ':selection') ?? '' : '' },
    { immediate: true, flush: 'sync' })
  watch(selected, value => { if (key.value) writePagePreference(key.value + ':selection', value) }, { flush: 'sync' })
  provide(standardCategoryBranchPreferenceKey, computed(() => key.value ? key.value + ':branches' : ''))
  return selected
}

export function hasStandardCategorySelection(id: string, categories: StandardLibraryCategory[], includeInactive = false, includePlaceholder = false) {
  return !id || categories.some(item => item.id === id && (includeInactive || item.isActive))
    || (includePlaceholder && id === '__unclassified__' && !categories.some(isUncategorized))
}
