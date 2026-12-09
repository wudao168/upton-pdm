const roleNameOrder = new Intl.Collator('zh-CN-u-co-pinyin', { numeric: true, sensitivity: 'base' })

export const compareRoleNames = (a: { name: string }, b: { name: string }) =>
  roleNameOrder.compare(a.name.trim(), b.name.trim())
