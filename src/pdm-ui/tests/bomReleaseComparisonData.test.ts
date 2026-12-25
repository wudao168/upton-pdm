import { describe, expect, it } from 'vitest'
import { compareReleaseSnapshots, compareSnapshotTime, releaseComparisonSnapshots } from '../src/bomReleaseComparison'
import type { BomComparisonSnapshot } from '../src/bomReleaseComparison'
import type { BomItem, BomVersion, ReleasePackageSummary } from '../src/types'

const item = (code: string, quantity = 1, extra: Partial<BomItem> = {}): BomItem => ({ sequence: 1, drawingNumber: code, name: code.trim().toUpperCase(), quantity, unit: '001', revision: 'A', complete: true, ...extra })
const snapshot = (id: string, items: BomItem[], versionNumber = 1): BomComparisonSnapshot => ({ id, label: id, items, versionNumber, releasedAt: `2026-10-${10 + versionNumber}T00:00:00Z` })

describe('发布包冻结BOM比较', () => {
  it('每个已发布包使用独立快照，过滤草稿及其他分类，保留无关联包的历史正式版本', () => {
    const versions = [
      { id: 'v1', kind: 'Standard', state: 'Released', label: 'S-B01', versionNumber: 1, items: [item('错误回退值')], createdAt: '2026-10-10' },
      { id: 'v2', kind: 'Standard', state: 'Released', label: 'S-V02', versionNumber: 2, items: [item('历史版本')], createdAt: '2026-10-12' },
      { id: 'draft', kind: 'Standard', state: 'Draft', items: [item('草稿')] },
    ] as BomVersion[]
    const packages = [
      { id: 'p1', number: 'RP-1', state: '已发布', scope: 'StandardFormal', standardBomVersionId: 'v1', publishedAt: '2026-10-11', standardBomSnapshot: [item('冻结1')] },
      { id: 'p2', number: 'RP-2', state: '已发布', scope: 'StandardSupplement', standardBomVersionId: 'v1', publishedAt: '2026-10-13', standardBomSnapshot: [item('冻结2')] },
      { id: 'draft', number: '未发布', state: '审批中', scope: 'StandardFormal' },
      { id: 'electrical', state: '已发布', scope: 'ElectricalFormal' },
    ] as ReleasePackageSummary[]
    const result = releaseComparisonSnapshots('Standard', versions, packages)
    expect(result.map(row => row.id)).toEqual(['package:p1', 'version:v2', 'package:p2'])
    expect(result.map(row => row.items[0]?.drawingNumber)).toEqual(['冻结1', '历史版本', '冻结2'])
    expect(result[0]?.packageNumber).toBe('RP-1')
    expect(result[0]?.label).toBe('S-V01')
  })

  it('同料号汇总且不修改源数据，各容器使用相同行键', () => {
    const a = [item('A', 0.1), item(' a ', 0.2), item('B', 1, { manuallyExcluded: true })]
    const before = JSON.stringify(a)
    const { rows } = compareReleaseSnapshots([snapshot('v1', a), snapshot('v2', [item('A', 0.3), item('C')], 2)])
    expect(rows.map(row => row.material.drawingNumber)).toEqual(['A', 'C'])
    expect(rows[0]?.cells[0]?.item?.quantity).toBe(0.3)
    expect(rows[0]?.cells[1]?.status).toBe('same')
    expect(rows[1]?.cells.map(cell => cell.status)).toEqual(['missing', 'added'])
    expect(JSON.stringify(a)).toBe(before)
  })

  it('以最早选择项标记增删改，空快照保留占位', () => {
    const snapshots = [snapshot('old', [item('A', 2), item('B'), item('C'), item('D')]),
      snapshot('mid', [item('A', 3), item('B', 1, { revision: 'B', displayRevision: 'S-V02' }), item('D', 1, { brand: 'UPTON', isWearPart: true }), item('E')], 2), snapshot('new', [], 3)]
    const { rows, counts } = compareReleaseSnapshots(snapshots)
    expect(rows.map(row => row.cells.length)).toEqual([3, 3, 3, 3, 3])
    const cell = (code: string) => rows.find(row => row.material.drawingNumber === code)?.cells[1]
    expect(cell('A')).toMatchObject({ status: 'changed', changes: [{ label: '数量', before: '2', after: '3' }] })
    expect(cell('B')).toMatchObject({ status: 'same', changes: [] })
    expect(cell('C')?.status).toBe('removed')
    expect(cell('D')?.changes).toContainEqual({ field: 'isWearPart', label: '易损件', before: '否', after: '是' })
    expect(rows.find(row => row.material.drawingNumber === 'E')?.cells.map(cell => cell.status)).toEqual(['missing', 'added', 'missing'])
    expect(counts).toEqual([{ added: 0, changed: 0, removed: 0 }, { added: 1, changed: 2, removed: 1 }, { added: 0, changed: 0, removed: 4 }])
  })

  it.each(['StandardLongLead', 'NonStandardLongLead', 'ElectricalLongLead'] as const)('%s仅比较实际包含的物料，不能按单套量判断变化', scope => {
    const formal = snapshot('formal', [item('A', 16), item('B'), item('C')])
    const longLead = { ...snapshot('longLead', [item('A', 2, { brand: 'UPTON' }), item('B', 2)], 2), release: { scope } as ReleasePackageSummary }
    const result = compareReleaseSnapshots([formal, longLead])
    expect(result.rows[0]?.cells[1]?.changes).toEqual([{ field: 'brand', label: '品牌', before: '—', after: 'UPTON' }])
    expect(result.rows[1]?.hasDifference).toBe(false)
    expect(result.rows[2]?.cells[1]?.status).toBe('missing')
    expect(result.counts[1]).toEqual({ added: 0, changed: 1, removed: 0 })
    const reversed = compareReleaseSnapshots([formal, longLead], 'longLead')
    expect(reversed.rows[2]?.cells[0]?.status).toBe('outside-scope')
    expect(reversed.counts[0]?.added).toBe(0)
    const next = { ...longLead, id: 'next', items: [item('A', 3, { brand: 'UPTON' })] }
    expect(compareReleaseSnapshots([longLead, next]).rows[0]?.cells[1]?.changes).toEqual([{ field: 'quantity', label: '数量', before: '2', after: '3' }])
  })

  it('相同总装范围的正式快照统计增删，不同范围只比较可比字段', () => {
    const base = { ...snapshot('base', [item('A', 2), item('B')]), release: { scope: 'StandardFormal', rootDocumentId: 'ROOT' } as ReleasePackageSummary }
    const next = { ...snapshot('next', [item('A', 3), item('C')], 2), release: { scope: 'StandardSupplement', rootDocumentId: 'root' } as ReleasePackageSummary }
    const other = { ...next, id: 'other', release: { ...next.release, rootDocumentId: 'other-root' } }
    const result = compareReleaseSnapshots([base, next, other])
    expect(result.counts[1]).toEqual({ added: 1, changed: 1, removed: 1 })
    expect(result.counts[2]).toEqual({ added: 0, changed: 0, removed: 0 })
    expect(result.rows.find(row => row.material.drawingNumber === 'B')?.cells[2]?.status).toBe('missing')
  })

  it('按发布时间升序排列', () => {
    expect([snapshot('v3', [], 3), snapshot('v1', [], 1), snapshot('v2', [], 2)].sort(compareSnapshotTime).map(row => row.id)).toEqual(['v1', 'v2', 'v3'])
  })
})
