import { describe, expect, it } from 'vitest'
import { deliveryTables, liveMetrics, liveTables, performanceTables, qualityTables, scheduleTable, type SelfLot } from '../src/selfProductionBoard'
import { visibleProductionTabs } from '../src/navigationAccess'

const base: SelfLot = { releaseId: 'r', lotId: 'self-a', projectId: 'p', project: 'P', package: 'RP', drawing: 'M', name: '轴',
  revision: 'A', unit: '件', assigned: 3, quantity: 3, qualified: 3, required: '2027-01-01', promised: '2026-12-31',
  received: '2026-12-31', passed: '2027-01-02', stage: '已合格', blocked: false, pending: [],
  schedule: [{ resourceGroupId: '磨床', date: '2026-12-31', hours: 3 }, { resourceGroupId: '机加', date: '2027-01-01', hours: 5 }],
  decisions: [
    { source: 'first', date: '2026-12-31', kind: 'Pass', quantity: 2 },
    { source: 'first', date: '2026-12-31', kind: 'Rework', quantity: 1 },
    { source: 'again', date: '2027-01-01', kind: 'Rework', quantity: 1 },
    { source: 'again', date: '2027-01-02', kind: 'Pass', quantity: 1 },
  ] }

describe('合并导航与自制看板', () => {
  it('供应商库在收货检验右侧，权限只授予看板时不能查看自制', () => {
    expect(visibleProductionTabs('external', () => true).at(-1)).toBe('suppliers')
    expect(visibleProductionTabs('self', code => code === 'production.self.board.view')).toEqual([])
    expect(visibleProductionTabs('self', code => code.startsWith('production.self.'))).toEqual(['schedule', 'board'])
  })
  it('首交和合格按不同目标月计算，分批返工不重复计交付', () => {
    const receipt = deliveryTables([base], '2026-12', '2027-01-03')[0].lines[0].cells
    expect(receipt.map(c => c.text)).toEqual(['1', '1', '1', '0', '0', '100.0%（1 / 1）', '1', '0'])
    const pass = deliveryTables([base], '2027-01', '2027-01-03')[1].lines[0].cells
    expect(pass.map(c => c.text)).toEqual(['1','1','0','1','0','0.0%（0 / 1）','1','0'])
    expect(pass[3].lots).toEqual([base])
  })
  it('分单位，复检再返工不计为初检，未知来源单列，跨资源组不重复算产量', () => {
    const other = { ...base, lotId: 'b', unit: '套' }
    const unknown = { ...base, lotId: 'c', decisions: [{ ...base.decisions[3], source: 'unknown' as const }] }
    const quality = qualityTables([base, other, unknown], '2027-01')
    expect(quality).toHaveLength(2)
    const metrics = quality.find(t => t.title.includes('件'))!.lines[0].cells
    expect(metrics.map(c => c.text)).toEqual(['0','0','—','0','2','1','50.0%（1 / 2）','1','0','0','1'])
    expect(metrics[6].lots).toEqual([base])
    const result = performanceTables([base], '2027-01', '2027-01-03', null, '')
    expect(result[0].lines).toHaveLength(1)
    expect(result[0].lines[0].cells[1].text).toBe('1')
  })
  it('质检和资源组绩效显示单位名称，同名不同编码的数量保持分列', () => {
    const item = { ...base, unit: '001' }
    expect(qualityTables([item], '2027-01')[0].title).toBe('按判定日期 · 个')
    expect(performanceTables([item], '2027-01', '2027-01-03', null, '')[0].title).toBe('资源组产出与质量 · 个')
    const groups = qualityTables([item, { ...base, lotId: 'b', unit: '003' }], '2027-01')
    expect(groups.map(g => g.title)).toEqual(['按判定日期 · 个（001）', '按判定日期 · 个（003）'])
    expect(groups.map(g => g.lines[0].cells[4].text)).toEqual(['2', '2'])
  })
  it('按实际排程组分摊，周跨月只取本月，缺工时日历不推算，未授权无工时列', () => {
    const usage = [{ date: '2027-01-01', resourceGroupId: '机加', availableHours: 4 }]
    const table = scheduleTable([base], usage, '2027-01', '周', '')
    expect(table.lines[0].label).toBe('2026-12-28 起 · 机加')
    expect(table.lines[0].cells.map(c => c.text)).toEqual(['1','4','5','125.0%（5 / 4）','1','0'])
    expect(scheduleTable([base], [], '2026-12', '日', '').lines[0].cells.map(c => c.text)).toEqual(['1','—','3','—','0','1'])
    expect(scheduleTable([base], null, '2027-01', '月', '').heads).toHaveLength(2)
  })
  it('部分流转各环节独立去重，已逾期与7天内到期互斥', () => {
    const partial = { ...base, pending: ['work', 'rework'], qualified: 1, passed: null }
    const upcoming = { ...partial, lotId: 'forthcoming', promised: '2027-01-07' }
    const rows = [partial, upcoming]
    expect(liveMetrics(rows, '2027-01-01').map(c => c.text)).toEqual(['0','0','2','0','2','1'])
    const projects = liveTables(rows, '2027-01-01')[0]
    expect(projects.lines[0].cells[8].lots).toEqual([upcoming])
  })
})
