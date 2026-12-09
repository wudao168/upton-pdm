import { computed, onScopeDispose, ref, shallowRef, watch, type Ref } from 'vue'
import { getOrganizationDirectory } from '../api'
import type { OrganizationDirectory } from '../types'

export function useProjectStaffingDirectory(open: Ref<boolean>, getToken: () => string | undefined, getDirectory: () => OrganizationDirectory) {
  const snapshot = shallowRef<{ token: string; directory: OrganizationDirectory }>()
  const directoryLoading = ref(false)
  const directoryError = ref('')
  const currentSnapshot = computed(() => snapshot.value?.token === getToken() ? snapshot.value : undefined)
  const directoryReady = computed(() => !getToken() || Boolean(currentSnapshot.value))
  const directory = computed(() => currentSnapshot.value?.directory ?? getDirectory())
  let pending: AbortController | undefined

  function cancelRefresh() {
    pending?.abort()
    pending = undefined
    directoryLoading.value = false
  }

  watch(open, value => { if (!value) cancelRefresh() }, { flush: 'sync' })
  onScopeDispose(cancelRefresh)

  async function refreshDirectory() {
    cancelRefresh()
    const token = getToken()
    snapshot.value = undefined
    directoryError.value = ''
    if (!token) return true

    const controller = new AbortController()
    pending = controller
    directoryLoading.value = true
    try {
      const value = await getOrganizationDirectory(token, controller.signal)
      if (controller.signal.aborted || token !== getToken()) return false
      snapshot.value = { token, directory: value }
      return true
    } catch {
      if (!controller.signal.aborted && token === getToken()) directoryError.value = '读取人员名单失败，请重试。'
      return false
    } finally {
      if (pending === controller) {
        pending = undefined
        directoryLoading.value = false
      }
    }
  }

  return { directory, directoryReady, directoryLoading, directoryError, refreshDirectory }
}
