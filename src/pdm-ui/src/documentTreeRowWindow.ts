import { computed, onBeforeUnmount, provide, watch, type InjectionKey, type Ref } from 'vue'
import { minimumWindowedRows } from './composables/useTableRowWindow'
import type { DocumentNode } from './types'

type ObserveTreeRow = (row: Element, update: (nearViewport: boolean) => void) => () => void

export const documentTreeRowWindow: InjectionKey<{ enabled: Readonly<Ref<boolean>>; observe: ObserveTreeRow }> = Symbol('document tree row window')

// The real row elements remain in the tree. Only their detailed contents follow the viewport.
export function provideDocumentTreeRowWindow(viewport: Ref<HTMLElement | null>, tree: Readonly<Ref<DocumentNode | undefined>>) {
  if (typeof IntersectionObserver === 'undefined') return

  const enabled = computed(() => {
    let remaining = minimumWindowedRows
    function enoughRows(node: DocumentNode): boolean {
      return --remaining === 0 || node.children.some(enoughRows)
    }
    return tree.value ? enoughRows(tree.value) : false
  })
  const rows = new Map<Element, (nearViewport: boolean) => void>()
  let observer: IntersectionObserver | undefined

  const observe: ObserveTreeRow = (row, update) => {
    rows.set(row, update)
    observer?.observe(row)
    return () => {
      observer?.unobserve(row)
      rows.delete(row)
    }
  }
  provide(documentTreeRowWindow, { enabled, observe })

  watch([viewport, enabled], ([root, windowed]) => {
    observer?.disconnect()
    observer = undefined
    if (!root || !windowed) return

    observer = new IntersectionObserver((entries, source) => {
      if (source !== observer) return
      for (const entry of entries) rows.get(entry.target)?.(entry.isIntersecting)
    }, { root, rootMargin: '200px 0px' })
    for (const row of rows.keys()) observer.observe(row)
  }, { flush: 'post' })

  onBeforeUnmount(() => observer?.disconnect())
}
