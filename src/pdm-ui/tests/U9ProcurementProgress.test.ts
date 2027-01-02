import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import U9ProcurementProgress from '../src/components/U9ProcurementProgress.vue'
import type { U9ProcurementProgress as Progress, U9ProcurementSyncRun } from '../src/types'

const progress: Progress = {
  stage: '核对明细', stages: [
    { name: '标准采购', pages: 1, rows: 0, elapsedMs: 42 },
    { name: '核对明细', pages: 0, rows: 0, elapsedMs: 30 },
    { name: '材料出库', pages: 105, rows: 104123, elapsedMs: 15200 },
    { name: '杂发出库', pages: 0, rows: 0, elapsedMs: 0 },
  ],
  pages: 106, rows: 104123, retries: 0, renewals: 0, elapsedMs: 16000, idleMs: 0, pending: [],
}
function run(status: U9ProcurementSyncRun['status'], data?: Progress): U9ProcurementSyncRun {
  return { id: 'run', triggerKind: 'Full', startedAt: '2027-01-01T00:00:00Z', status,
    sourceRowCount: 0, storedRowCount: 0, projectCount: 2963, progress: data }
}

describe('备料同步常驻单据', () => {
  it('转入后续阶段仍标记前面的缺口，补齐后清除，耗时短和零行均保留', async () => {
    const wrapper = mount(U9ProcurementProgress, { props: { active: false, delayed: false,
      run: run('Running', { ...progress, deferredBatches: 1, pageGaps: [
        { stage: '材料出库', scope: '项目号', batch: 1, page: 46, pendingRows: 1, skippedPositions: [678], reason: '待补读' },
      ] }) } })
    const items = () => wrapper.findAll('.stage-list > div').map(item => item.text())
    expect(items()[4]).toContain('材料出库待补读')
    expect(items()[5]).toContain('杂发出库已读取0 秒0 页 · 0 行')
    expect(wrapper.get('.processing').text()).toContain('核对明细')
    await wrapper.setProps({ run: run('Succeeded', progress) })
    expect(items()[4]).toContain('材料出库已完成')
    expect(items()[7]).toContain('无需查询')
    expect(wrapper.text()).not.toContain('待补读')
    expect(wrapper.get('.processing').text()).toContain('快照已提交')
    expect(wrapper.get('.processing').text()).not.toContain('提交快照 0 秒')
    await wrapper.setProps({ run: run('Succeeded') })
    expect(items().every(text => text.endsWith('无记录—'))).toBe(true)
    expect(wrapper.text()).not.toContain('104,123')
    wrapper.unmount()
  })

  it('中断和失败只标记实际停止阶段，综合查询不虚构各单据用时', async () => {
    const wrapper = mount(U9ProcurementProgress, { props: { active: false, delayed: false } })
    for (const status of ['Interrupted', 'Failed'] as const) {
      await wrapper.setProps({ run: run(status, { ...progress, stage: '材料出库' }) })
      expect(wrapper.get('.stage-list .attention').text()).toBe(status === 'Interrupted' ? '已中断' : '失败')
      expect(wrapper.get('.stage-list').text()).toContain('转换入库未执行')
      expect(wrapper.text()).not.toContain('快照已提交')
    }
    await wrapper.setProps({ run: run('Succeeded', { ...progress,
      stage: '综合查询', stages: [{ name: '综合查询', elapsedMs: 1200, rows: 3700, pages: 1 }] }) })
    expect(wrapper.get('.processing').text()).toContain('综合查询 1 秒')
    expect(wrapper.findAll('.stage-heading small').map(x => x.text())).toEqual(Array(8).fill('合并查询'))
    wrapper.unmount()
  })
})
