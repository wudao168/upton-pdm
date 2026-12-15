export const breathCycleMs = 1800

// Keep the same phase when zoom or data refresh recreates the map layer.
export function startBreathing(element: HTMLElement, started: number, low: Keyframe, high: Keyframe) {
  if (!element.animate) return
  const animation = element.animate([
    { ...low, easing: 'ease-in-out' },
    { ...high, easing: 'ease-in-out' },
    low,
  ], { duration: breathCycleMs, iterations: Infinity })
  animation.startTime = started
  return () => animation.cancel()
}
