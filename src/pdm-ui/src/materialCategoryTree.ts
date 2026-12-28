type Category = { code: string; parentCode?: string | null; sortOrder?: number }
export type CategoryTreeNode<T> = T & { children: CategoryTreeNode<T>[] }

/** 料品分类与同步范围共用层级及顺序。旧数据缺少上级或出现循环时保留可见入口。 */
export function buildCategoryTree<T extends Category>(categories: readonly T[]): CategoryTreeNode<T>[] {
  const source = [...categories].sort((a, b) => a.sortOrder == null || b.sortOrder == null
    ? 0 : a.sortOrder - b.sortOrder || a.code.localeCompare(b.code))
  const nodes = new Map(source.map(category => [category.code, { ...category, children: [] } as CategoryTreeNode<T>]))
  const roots: CategoryTreeNode<T>[] = []
  for (const node of nodes.values()) {
    const parent = node.parentCode ? nodes.get(node.parentCode) : undefined
    const seen = new Set([node.code])
    let ancestor = parent
    while (ancestor && !seen.has(ancestor.code)) {
      seen.add(ancestor.code)
      ancestor = ancestor.parentCode ? nodes.get(ancestor.parentCode) : undefined
    }
    if (parent && !ancestor) parent.children.push(node)
    else roots.push(node)
  }
  return roots
}
