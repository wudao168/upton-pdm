export function forwardAbortSignal(source: AbortSignal | null | undefined, controller: AbortController) {
  if (!source) return
  const forward = () => controller.abort(source.reason)
  if (source.aborted) {
    forward()
    return
  }
  source.addEventListener('abort', forward, { once: true })
  return () => source.removeEventListener('abort', forward)
}
