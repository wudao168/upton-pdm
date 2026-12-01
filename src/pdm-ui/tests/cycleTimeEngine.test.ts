import { describe, expect, it } from 'vitest'
import {
  cycleTimeArrivalTime, maxCycleTimeJobs, maxCycleTimeStations, run, savedSyncGroups, validate,
  type CycleTimeConfig, type CycleTimeStep,
} from '../src/designTools/cycleTimeEngine.js'

function step(id: string, duration: number, preds: string[] = [], overrides: Partial<CycleTimeStep> = {}): CycleTimeStep {
  return { id, name: id, resource: id, resources: [id], duration, preds, sync: '', handoff: 'none', target: '', buffer: '', ...overrides }
}

function scheme(steps: CycleTimeStep[], overrides: Partial<CycleTimeConfig> = {}): CycleTimeConfig {
  return {
    project: { number: 'CT-026', name: '双工位检测线', customer: '', author: '', notes: '' },
    resources: [],
    steps,
    quantity: 2,
    feed: 30,
    stations: 1,
    sharedResources: [],
    ...overrides,
  }
}

describe('节拍计算引擎', () => {
  it('保留原示例的出件时间和节拍', () => {
    const result = run(scheme([
      step('leak', 6),
      step('transfer', 2, ['leak'], { handoff: 'buffer', target: 'helium', buffer: '缓冲位' }),
      step('helium', 8, ['transfer']),
    ]))

    expect(result).toMatchObject({ first: 16, total: 46, mean: 30, steady: { value: 30 }, capacity: { value: 8 } })
    expect(result.outputs).toEqual([{ piece: 1, time: 16 }, { piece: 2, time: 46 }])
  })

  it('按公用模块的独占规则调度多工位并记录等待区间', () => {
    const result = run(scheme([step('检测', 6)], { feed: 0, stations: 2, sharedResources: ['检测'] }))

    expect(result.outputs).toEqual([{ piece: 1, time: 6, station: 1 }, { piece: 2, time: 12, station: 2 }])
    expect(result.conflicts).toMatchObject([{
      piece: 2, station: 2, resource: '公用 / Shared · 检测', start: 0, end: 6, readyAt: 0, actualStart: 6, blockerPiece: 1,
    }])
    expect(result.capacity?.value).toBe(6)
  })

  it('按投料批次排程，最后一批只补足生产数量，按件计算平均节拍', () => {
    const config = scheme([step('上料', 2), step('检测', 1, ['上料'])], {
      quantity: 7, feed: 20, feedQuantity: 3,
    })
    const result = run(config)
    expect(result.outputs.map(output => output.time)).toEqual([3, 5, 7, 23, 25, 27, 43])
    expect(result.mean).toBeCloseTo(40 / 6)
    expect(result.steady).toMatchObject({ value: 20 / 3, period: 20, count: 3, intervals: [16, 2, 2] })
    expect(result.capacity?.value).toBe(2)
    expect(result.outputs.map(output => cycleTimeArrivalTime(output.piece, config.feed, config.feedQuantity)))
      .toEqual([0, 0, 0, 20, 20, 20, 40])
  })

  it('按实际设备负载计算受产能限制的单件节拍', () => {
    const result = run(scheme([step('工装', 7), step('检测', 2, ['工装'])], {
      quantity: 5, feed: 10, feedQuantity: 3,
    }))
    expect(result.outputs.map(output => output.time)).toEqual([9, 16, 23, 30, 37])
    expect(result.steady?.value).toBe(7)
    expect(result.capacity?.value).toBe(7)
  })

  it('多工位同时投料时保留并行出件和重复间隔', () => {
    const result = run(scheme([step('检测', 2)], { quantity: 5, feed: 10, feedQuantity: 3, stations: 2 }))
    expect(result.outputs.map(output => output.time)).toEqual([2, 2, 4, 12, 12])
    expect(result.steady).toMatchObject({ value: 10 / 3, period: 10, count: 3, intervals: [8, 0, 2] })
    expect(result.capacity?.value).toBe(1)
  })

  it('零间隔时全部到料，大批次只记录有限的间隔样本，投料数量须为有效整数', () => {
    const steps = [step('检测', 2)]
    expect(run(scheme(steps, { quantity: 3, feed: 0, feedQuantity: 2 })))
      .toEqual(run(scheme(steps, { quantity: 3, feed: 0 })))
    const large = run(scheme(steps, { quantity: 3, feed: 2 * maxCycleTimeJobs, feedQuantity: maxCycleTimeJobs }))
    expect(large.outputs.map(output => output.time)).toEqual([2, 4, 6])
    expect(large.steady).toMatchObject({ value: 2, count: maxCycleTimeJobs })
    expect(large.steady?.intervals).toHaveLength(64)
    for (const feedQuantity of [0, -1, 1.5, '', '0x2', maxCycleTimeJobs + 1]) {
      expect(validate(scheme(steps, { feedQuantity })).map(issue => issue.message)).toContain('投料数量须为 1–150000 的整数')
    }
  })

  it('复用已经完成的首批结果计算超过观察窗口的批次', () => {
    const result = run(scheme([step('上料', 2), step('检测', 1, ['上料'])], {
      quantity: 2051, feed: 5000, feedQuantity: 2050,
    }))
    expect(result.outputs.at(-1)?.time).toBe(5003)
    expect(result.steady).toMatchObject({ value: 5000 / 2050, period: 5000, count: 2050 })
    expect(result.steady?.intervals.slice(0, 2)).toEqual([902, 2])
  })

  it('保留旧方案同步组和同时占用独占模块的校验', () => {
    const config = scheme([
      step('上料', 1, [], { sync: '启动', resources: ['机械手'] }),
      step('下料', 1, [], { sync: '启动', resources: ['机械手'] }),
    ])

    expect(savedSyncGroups(config)).toMatchObject([['启动', [{ label: '1 · 上料' }, { label: '2 · 下料' }]]])
    expect(validate(config)).toMatchObject([{ code: 'sync-resource', stepId: '上料', relatedStepIds: ['上料', '下料'] }])
    expect(() => run(config)).toThrow('同步组「启动」')
  })

  it('校验循环依赖和计算规模上限', () => {
    const config = scheme([step('a', 1, ['b']), step('b', 1, ['a'])], {
      quantity: maxCycleTimeJobs,
      stations: maxCycleTimeStations + 1,
    })
    expect(validate(config).map(issue => issue.message)).toEqual(expect.arrayContaining([
      expect.stringContaining('动作实例'), expect.stringContaining('工位数'), expect.stringContaining('循环'),
    ]))
  })
})
