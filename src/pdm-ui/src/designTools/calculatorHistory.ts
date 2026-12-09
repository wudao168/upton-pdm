export function canOpenCalculatorHistoryRow(event: MouseEvent) {
  if (event.defaultPrevented) return false
  const target = event.target
  if (target instanceof Element && target.closest('button, a, input, select, textarea, label, [role="button"], [contenteditable]')) return false

  const row = event.currentTarget
  if (!(row instanceof Element)) return false
  const selection = row.ownerDocument.getSelection()
  return !selection || selection.isCollapsed || !row.contains(selection.anchorNode) && !row.contains(selection.focusNode)
}
