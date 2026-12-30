import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus from 'element-plus'
import { expect, it } from 'vitest'
import BomManager from '../src/components/BomManager.vue'
import { resolveUserDisplayName, userDisplayNameKey } from '../src/userDisplay'
import type { BomItem, PdmUser } from '../src/types'

const directory = [{ username: 'admin', displayName: '系统管理员' }, { username: 'legacy', displayName: '李工' }] as PdmUser[]
const display = (username?: string | null) => resolveUserDisplayName(directory, username)
const row: BomItem = { id: 'work', drawingNumber: 'STD-001', kind: 'Standard', sequence: 1,
  name: '定位块', quantity: 1, unit: '001', revision: 'W1', complete: true, source: 'Manual' }
const props = { nonStandard: [], electrical: [], declarations: [], pending: false, editable: true }
const global = { plugins: [ElementPlus], stubs: { Teleport: true }, provide: { [userDisplayNameKey]: display } }

it('回收站按人员目录显示删除人和历史经办人，缺姓名不回显账号，恢复仍用原行 ID', async () => {
  const deleted: BomItem = { ...row, manuallyExcluded: true, deletedBy: 'ADMIN', deleteReason: '保留原始原因' }
  const legacy: BomItem = { ...deleted, sequence: 2, id: 'legacy-id', drawingNumber: 'STD-002', deletedBy: undefined,
    deleteReason: undefined, reconciliationUpdatedBy: 'legacy', reconciliationNote: '已由legacy移入回收站。原因：调整' }
  const unknown: BomItem = { ...deleted, sequence: 3, id: 'unknown-id', drawingNumber: 'STD-003', deletedBy: 'missing.user' }
  const wrapper = mount(BomManager, { props: { ...props, standard: [deleted, legacy, unknown] }, global })
  try {
    await wrapper.findAll('.pdm-bom-selection-actions button').find(button => button.text() === '回收站 3')!.trigger('click')
    await flushPromises()
    const table = wrapper.get('.pdm-bom-recycle-table')
    const person = (code: string) => table.findAll('tbody tr').find(tr => tr.text().includes(code))!.findAll('td')[5]!.text()
    expect(person('STD-001')).toBe('系统管理员')
    expect(person('STD-002')).toBe('李工')
    expect(person('STD-003')).toBe('姓名待补充')
    expect(table.text()).toContain('保留原始原因')
    expect(table.text()).toContain('已由李工移入回收站')
    expect(table.html()).not.toMatch(/ADMIN|missing\.user|由legacy/)
    await table.findAll('tbody tr').find(tr => tr.text().includes('STD-002'))!.get('input').setValue(true)
    await wrapper.findAll('.pdm-bom-recycle-dialog footer button').find(button => button.text() === '恢复选中')!.trigger('click')
    expect(wrapper.emitted('batchRestore')).toEqual([[['legacy-id'], 'Original']])
    expect(legacy.reconciliationUpdatedBy).toBe('legacy')
  } finally { wrapper.unmount() }
})

it('无需发布确认人的悬停提示也按姓名显示', async () => {
  const confirmation = { token: 'snapshot', actor: 'admin', confirmedAt: '2026-12-30', reason: '已确认' }
  const wrapper = mount(BomManager, { props: { ...props, standard: [{ ...row, releaseConfirmation: confirmation }],
    requestedBomKind: 'Standard' }, global })
  try {
    await flushPromises()
    const title = wrapper.get('.pdm-bom-table tbody tr[title]').attributes('title')
    expect(title).toContain('确认人：系统管理员')
    expect(title).not.toContain('admin')
  } finally { wrapper.unmount() }
})
