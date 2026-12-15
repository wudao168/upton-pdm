import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'

/** 屏内轮播只更新本地选中项，不触发报表重新读取。 */
export function useBoardPresentation(
  active: () => boolean, target: () => HTMLElement | null | undefined,
  advance?: () => void, intervalMs = 15_000,
) {
  const motion = window.matchMedia?.('(prefers-reduced-motion: reduce)')
  const reducedMotion = ref(!!motion?.matches)
  const paused = ref(reducedMotion.value)
  const visible = ref(!document.hidden)
  const playing = computed(() => active() && visible.value && !paused.value)
  const fullscreen = ref(false)
  const fullscreenError = ref('')
  let timer: number | undefined
  let entered: HTMLElement | undefined

  function restart() {
    window.clearInterval(timer)
    if (playing.value && advance) timer = window.setInterval(advance, intervalMs)
  }
  function togglePlayback() { paused.value = !paused.value }
  function syncMotion() {
    reducedMotion.value = !!motion?.matches
    if (reducedMotion.value) paused.value = true
  }
  function syncVisibility() { visible.value = !document.hidden }
  function syncScreen() {
    fullscreen.value = !!entered && document.fullscreenElement === entered
    if (!fullscreen.value) entered = undefined
  }
  async function exit() {
    if (entered && document.fullscreenElement === entered) await document.exitFullscreen()
    syncScreen()
  }
  async function toggleFullscreen() {
    fullscreenError.value = ''
    try {
      if (fullscreen.value) return await exit()
      const element = target()
      if (!element?.requestFullscreen || !document.fullscreenEnabled) {
        fullscreenError.value = '当前环境不支持全屏，请使用浏览器全屏功能。'
        return
      }
      entered = element
      await element.requestFullscreen()
      if (!active() || target() !== element) {
        if (document.fullscreenElement === element) await document.exitFullscreen()
        return
      }
      syncScreen()
    } catch {
      syncScreen()
      fullscreenError.value = '全屏切换失败，请检查浏览器权限后重试。'
    }
  }
  watch(playing, restart)
  watch(active, enabled => {
    if (!enabled) {
      fullscreenError.value = ''
      void exit().catch(syncScreen)
    }
  })
  onMounted(() => {
    motion?.addEventListener?.('change', syncMotion)
    document.addEventListener('visibilitychange', syncVisibility)
    document.addEventListener('fullscreenchange', syncScreen)
    restart()
  })
  onBeforeUnmount(() => {
    window.clearInterval(timer)
    motion?.removeEventListener?.('change', syncMotion)
    document.removeEventListener('visibilitychange', syncVisibility)
    document.removeEventListener('fullscreenchange', syncScreen)
    void exit().catch(syncScreen)
  })
  return { fullscreen, fullscreenError, playing, reducedMotion, toggleFullscreen, togglePlayback, restart }
}
