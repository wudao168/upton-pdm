import { describe, expect, it } from 'vitest'
import { documentVersionSummary, bomRevisionLabel, drawingRevisionHint, drawingRevisionLabel, packageRevisionLabel, packageRevisionHint } from '../src/drawingRevision'
import type { BomItem, BomVersion, ReleasePackageSummary } from '../src/types'

const item: BomItem = { sequence: 1, drawingNumber: 'PART', name: '底板', quantity: 1, unit: '个', revision: 'W1', complete: true, sourceDocumentId: 'model' }
const release = (raw = 'W1', target = 'A'): ReleasePackageSummary => ({ id: 'rp', number: 'RP-1', state: '已发布', scope: 'NonStandardWithDrawing',
  standardBomSnapshot: [], nonStandardBomSnapshot: [{ ...item, revision: raw }], electricalBomSnapshot: [],
  versionBindings: [{ documentId: 'model', versionId: 'source', revision: raw, sha256: 'hash', publish: true, targetRevision: target }],
  steps: [], workflowVersion: 1, selectedBomItemIds: [], createsManufacturingBaseline: true, locksDocuments: true })

describe('统一图纸版次', () => {
  it.each(['Standard', 'Electrical'] as const)('%s当前BOM与对应发布记录一致，刷新后采用新发布版本而不影响新增行', kind => {
    const prefix = kind === 'Standard' ? 'S' : 'E'
    const row = { ...item, id: 'row', kind, unit: '001', displayRevision: '未发布' }
    const published = (number: number, state = '已发布'): ReleasePackageSummary => ({ ...release(), id: `release-${number}`, state, scope: kind === 'Standard' ? 'StandardFormal' : 'ElectricalFormal',
      publishedAt: `2026-10-${number + 10}`, versionBindings: [], nonStandardBomSnapshot: [],
      standardBomSnapshot: kind === 'Standard' ? [row] : [], electricalBomSnapshot: kind === 'Electrical' ? [row] : [],
      standardBomRevision: kind === 'Standard' ? `${prefix}-P700016-2-B0${number}` : undefined,
      electricalBomRevision: kind === 'Electrical' ? `${prefix}-P700016-2-B0${number}` : undefined })
    const history = [published(3), published(6), published(9, '审批中')]
    expect(bomRevisionLabel(row, history)).toBe(`${prefix}-P700016-2-V06`)
    expect(bomRevisionLabel({ ...row, displayRevision: `${prefix}-P700016-2-V03` }, history)).toBe(`${prefix}-P700016-2-V06`)
    expect(bomRevisionLabel({ ...row, displayRevision: `${prefix}-P700016-2-V03` }, [published(9, '审批中')])).toBe(`${prefix}-P700016-2-V03`)
    expect(bomRevisionLabel({ ...row, drawingNumber: 'NEW' }, history)).toBe('未发布')
    expect(bomRevisionLabel({ ...row, unit: '002' }, history)).toBe('未发布')
    expect(bomRevisionLabel({ ...row, displayRevision: 'A' }, history)).toBe('A')
    expect(bomRevisionLabel({ ...row, sourceDocumentId: undefined, revision: 'A' }, history)).toBe('A')
    expect(packageRevisionLabel(row, history[1]!)).toBe(`${prefix}-P700016-2-V06`)
    expect(packageRevisionHint(row, history[1]!)).toContain(`${kind === 'Standard' ? '标准件' : '电气件'}BOM发布版本`)
    expect(row.revision).toBe('W1')
  })
  it('缺失包内版本号时使用冻结版本编号，历史版本不取最新工作区版本', () => {
    const row = { ...item, id: 'historical-row', kind: 'Electrical' as const, displayRevision: '未发布' }
    const version = { id: 'version-3', kind: 'Electrical', versionNumber: 3, state: 'Released', label: 'E-P700016-2-B03', items: [row] } as BomVersion
    const value = { ...release(), scope: 'ElectricalFormal' as const, electricalBomVersionId: version.id, versionBindings: [], electricalBomSnapshot: [row] }
    expect(bomRevisionLabel(row, [value], [version])).toBe('E-P700016-2-V03')
    expect(bomRevisionLabel(row, [], [version])).toBe('E-P700016-2-V03')
    expect(bomRevisionLabel(row, [], [{ ...version, state: 'Draft' }])).toBe('未发布')
  })
  it.each(['Standard', 'Electrical'] as const)('%s历史记录和冻结行缺少物料版次时只采用匹配的已发布版本', kind => {
    const prefix = kind === 'Standard' ? 'S' : 'E'
    const current = { ...item, id: 'legacy', kind, sourceDocumentId: undefined }
    for (const revision of [undefined, null, '   ']) {
      // 旧接口返回的快照可能省略新版必填字段。
      const historical: BomItem = JSON.parse(JSON.stringify({ ...current, revision }))
      const version = { id: 'legacy-version', kind, versionNumber: 3, state: 'Released',
        label: prefix + '-P700016-2-B03', items: [historical] } as BomVersion
      expect(bomRevisionLabel(historical)).toBe('未发布')
      expect(bomRevisionLabel(current, [], [version])).toBe(prefix + '-P700016-2-V03')
      expect(bomRevisionLabel(historical, [], [version])).toBe(prefix + '-P700016-2-V03')
      expect(bomRevisionLabel({ ...historical, id: 'new' }, [], [version])).toBe('未发布')
      expect(bomRevisionLabel(historical, [], [{ ...version, state: 'Draft' }])).toBe('未发布')
      expect(packageRevisionHint(historical, { ...release(), state: '审批中' })).toBe('待发布；存档版本：—')
    }
  })
  it.each(['Standard', 'Electrical'] as const)('%s同料号新增行、套件和配件不能继承旧行的BOM发布版本', kind => {
    const old = { ...item, id: 'old', releaseTrackingId: 'lineage-old', kind, sourceDocumentId: undefined, unit: '001' }
    const published = { ...release(), scope: kind === 'Standard' ? 'StandardFormal' as const : 'ElectricalFormal' as const,
      versionBindings: [], nonStandardBomSnapshot: [], standardBomRevision: 'S-P-V07', electricalBomRevision: 'E-P-V07',
      standardBomSnapshot: kind === 'Standard' ? [old] : [], electricalBomSnapshot: kind === 'Electrical' ? [old] : [] }
    const expected = kind === 'Standard' ? 'S-P-V07' : 'E-P-V07'
    expect(bomRevisionLabel(old, [published])).toBe(expected)
    expect(bomRevisionLabel({ ...old, id: 'regenerated', releaseTrackingId: 'lineage-old' }, [published])).toBe(expected)
    for (const source of ['Manual', 'EngineeringKit', 'MaterialRelation'] as const) {
      const added: BomItem = { ...old, id: `new-${source}`, releaseTrackingId: `new-${source}`, source, displayRevision: expected }
      expect(bomRevisionLabel(added, [published])).toBe('未发布')
    }
    expect(bomRevisionLabel({ ...old, id: undefined, releaseTrackingId: undefined }, [published])).toBe('未发布')
    expect(bomRevisionLabel({ ...old, id: 'summary', releaseTrackingId: undefined, summaryItemIds: ['old'] }, [published])).toBe(expected)
  })
  it('标准件没有独立版本时采用该发布包冻结的BOM版本，保留已有物料版本', () => {
    const standard = { ...item, kind: 'Standard' as const }
    const packageA = { ...release(), scope: 'StandardSupplement' as const, standardBomRevision: 'S-P700016-2-B03', versionBindings: [] }
    expect(packageRevisionLabel(standard, packageA)).toBe('S-P700016-2-V03')
    expect(packageRevisionLabel(standard, { ...packageA, standardBomRevision: 'S-P700016-2-V04' })).toBe('S-P700016-2-V04')
    expect(packageRevisionLabel({ ...standard, revision: 'A' }, packageA)).toBe('A')
    expect(packageRevisionHint(standard, packageA)).toBe('标准件BOM发布版本：S-P700016-2-V03；取自本次发布包冻结记录')
    expect(standard.revision).toBe('W1')
  })
  it('原件和复制件同包采用本次发布版次，后续单独增补不能借用另一物料的版次', () => {
    const original = { ...item, id: 'original', kind: 'NonStandard' as const }
    const copy: BomItem = { ...original, id: 'copy', copiedFromBomItemId: 'original', source: 'MaterialCopy', drawingNumber: 'copy-code' }
    const together = { ...release('A-W1', 'B'), scope: 'NonStandardSupplement' as const, publishedAt: '2026-12-22',
      nonStandardBomSnapshot: [original, copy], selectedBomItemIds: ['original', 'copy'] }
    const later = { ...together, ...release('B-W1', 'C'), nonStandardBomSnapshot: [original, copy],
      scope: 'NonStandardSupplement' as const, id: 'rp2', publishedAt: '2026-12-23' }
    expect(bomRevisionLabel(original, [together])).toBe('B')
    expect(bomRevisionLabel(copy, [together])).toBe('B')
    expect(bomRevisionLabel(original, [{ ...later, selectedBomItemIds: ['copy'] }, together])).toBe('B')
    expect(bomRevisionLabel(copy, [{ ...later, selectedBomItemIds: ['original'] }, together])).toBe('B')
    expect(bomRevisionLabel(copy, [{ ...later, selectedBomItemIds: ['copy'] }, together])).toBe('C')
    expect(bomRevisionLabel(original, [{ ...later, selectedBomItemIds: ['original'] }, together])).toBe('C')
  })
  it('旧标准件记录缺少BOM版本时提示核对，不臆造版本', () => {
    expect(packageRevisionLabel({ ...item, kind: 'Standard' }, { ...release(), scope: 'StandardFormal', versionBindings: [] })).toBe('BOM发布版本待核对')
  })
  it('图纸序号不受发布字母影响，缺失映射时不猜测', () => {
    expect(documentVersionSummary({ drawingVersionNumber: 4, publishedVersion: 'A', version: 'A-W1' })).toBe('图纸版本 V4 · 发布版本 A')
    expect(documentVersionSummary({ version: 'A-W1' })).toBe('图纸版本 待核对 · 发布版本 未发布')
  })
  it('发布中和驳回均保留上次成功发布版本', () => {
    const current = release('A-W2', 'B')
    current.versionBindings![0]!.previousReleasedRevision = 'A'
    for (const state of ['发布中', 'Publishing', '审批中', '已驳回'])
      expect(packageRevisionLabel(item, { ...current, state })).toBe('A')
  })
  it.each([['W1', 'A-D'], ['W99', 'A-D'], ['A', 'A'], ['A-W1', 'B-D'],
    ['B-W12', 'C-D'], ['Z-W1', '版次已达 Z（待处理）'], ['Rev-12', 'Rev-12']])('%s 显示 %s', (raw, expected) => {
    expect(drawingRevisionLabel(raw)).toBe(expected)
  })
  it('当前BOM采用最近成功发布版本，保持原始存档标识用于保存', () => {
    expect(bomRevisionLabel(item, [release('A-W1', 'B'), release()])).toBe('B')
    expect(bomRevisionLabel({ ...item, revision: 'A-W2' }, [release()])).toBe('A')
    expect(item.revision).toBe('W1')
  })
  it('发布前显示拟发布，发布后使用同一冻结绑定的正式版次', () => {
    expect(packageRevisionLabel(item, { ...release(), state: '审批中' })).toBe('未发布')
    expect(packageRevisionLabel(item, release())).toBe('A')
    expect(packageRevisionLabel({ ...item, revision: 'A-W1' }, release('A-W1', 'B'))).toBe('B')
  })
  it('历史缺失绑定时标记待核对，不能直接把W1替换为A', () => {
    expect(packageRevisionLabel(item, { ...release(), versionBindings: null })).toBe('历史版次待核对')
  })
  it('未存储目标版次的旧发布绑定仍显示正式字母，不保留草稿后缀', () => {
    const value = release('A-W2', '')
    expect(packageRevisionLabel({ ...item, revision: 'A-W2' }, value)).toBe('B')
  })
  it('中文悬浮提示区分草稿、修订和已发布源存档', () => {
    expect(drawingRevisionHint('W7')).toBe('设计中；尚未正式发布')
    expect(drawingRevisionHint('A-W2')).toBe('修订中；当前生产使用 A 版')
    expect(drawingRevisionHint('W1', 'A')).toBe('已发布')
  })
})
