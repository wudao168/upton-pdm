import { ref, watch } from 'vue'
import { PdmApiError, previewChildProjectCodes } from '../api'

type PreviewInput = { scope: Parameters<typeof previewChildProjectCodes>[0]; count: number; token: string }

export function useChildProjectCodePreview(getInput: () => PreviewInput | undefined) {
  const codes = ref<string[]>([])
  const pending = ref(false)
  const error = ref('')
  const revision = ref(0)
  watch([getInput, revision], ([input], _, onCleanup) => {
    codes.value = []
    error.value = ''
    pending.value = Boolean(input)
    if (!input) return
    const controller = new AbortController()
    const timer = window.setTimeout(async () => {
      try {
        const result = await previewChildProjectCodes(input.scope, input.count, input.token, controller.signal)
        if (!controller.signal.aborted) codes.value = result
      } catch (cause) {
        if (!controller.signal.aborted)
          error.value = cause instanceof PdmApiError && cause.status === 400 ? cause.message : '暂时无法预览子项目号'
      } finally {
        if (!controller.signal.aborted) pending.value = false
      }
    }, 120)
    onCleanup(() => {
      window.clearTimeout(timer)
      controller.abort()
    })
  })
  return { codes, pending, error, refresh: () => { revision.value++ } }
}
