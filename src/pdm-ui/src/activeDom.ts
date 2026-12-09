/** v-show 页面保留编辑状态，隐藏期间不参与全局表现增强。 */
export function isInactiveDom(element: Element) {
  return Boolean(element.closest('[hidden], [aria-hidden="true"], [style*="display: none"], [style*="display:none"]'))
}

/** 按当前 DOM 层级合并本批变更。同级节点无需彼此比较，移动过的子树按最终位置处理。 */
export function* connectedSubtreeRoots(elements: Set<Element>) {
  for (const element of elements) {
    if (!element.isConnected) continue
    let ancestor = element.parentElement
    while (ancestor && !elements.has(ancestor)) ancestor = ancestor.parentElement
    if (!ancestor) yield element
  }
}

export function observeControlChanges(selector: string, attributes: string[], update: (control: HTMLElement) => void) {
  const collect = (root: Element, controls: Set<HTMLElement>) => {
    if (root instanceof HTMLElement && root.matches(selector)) controls.add(root)
    if (root.childElementCount) root.querySelectorAll<HTMLElement>(selector).forEach(control => controls.add(control))
  }
  const observer = new MutationObserver(records => {
    const subtrees = new Set<Element>()
    const controls = new Set<HTMLElement>()
    for (const record of records) {
      const target = record.target instanceof Element ? record.target : record.target.parentElement
      if (!target?.isConnected) continue
      if (record.type === 'attributes') subtrees.add(target)
      else for (const node of record.addedNodes) if (node instanceof Element) subtrees.add(node)
      const control = target.closest<HTMLElement>(selector)
      if (control) controls.add(control)
    }
    for (const root of connectedSubtreeRoots(subtrees)) collect(root, controls)
    controls.forEach(update)
  })
  observer.observe(document.body, { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: attributes })
  document.body.querySelectorAll<HTMLElement>(selector).forEach(update)
  return () => observer.disconnect()
}
