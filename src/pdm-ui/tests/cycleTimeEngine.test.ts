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
    expect(result.outputs).toEqual([{ piece: 1, cycle: 1, time: 16 }, { piece: 2, cycle: 2, time: 46 }])
  })

  it('按公用模块的独占规则调度多工位并记录等待区间', () => {
    const result = run(scheme([step('检测', 6)], { feed: 0, stations: 2, sharedResources: ['检测'] }))

    expect(result.outputs).toEqual([{ piece: 1, cycle: 1, time: 6, station: 1 }, { piece: 2, cycle: 2, time: 12, station: 2 }])
    expect(result.conflicts).toMatchObject([{
      piece: 2, station: 2, resource: '公用 / Shared · 检测', start: 0, end: 6, readyAt: 0, actualStart: 6, blockerPiece: 1,
    }])
    expect(result.capacity?.value).toBe(6)
  })

  it.each([[1, 100], [2, 50], [5, 20]])('100 秒的循环每次投 %i 件时按 %i 秒每件计算', (feedQuantity, perPiece) => {
    const result = run(scheme([step('检测', 100)], { quantity: 1, feed: 20, feedQuantity }))
    expect(result).toMatchObject({ first: 100, total: 100, mean: null,
      steady: { value: perPiece, period: 100, count: feedQuantity, cycleCount: 1, intervals: [100] },
      capacity: { value: perPiece, period: 100, count: feedQuantity, cycleCount: 1 } })
    expect(result.cycles).toEqual([{ cycle: 1, firstPiece: 1, pieceCount: 1, arrival: 0, time: 100 }])
    expect(result.events).toHaveLength(1)
  })

  it('每次循环只执行一次工序，末批只补足生产数量', () => {
    const config = scheme([step('上料', 2), step('检测', 1, ['上料'])], {
      quantity: 7, feed: 20, feedQuantity: 3,
    })
    const result = run(config)
    expect(result.cycles).toEqual([
      { cycle: 1, firstPiece: 1, pieceCount: 3, arrival: 0, time: 3 },
      { cycle: 2, firstPiece: 4, pieceCount: 3, arrival: 20, time: 23 },
      { cycle: 3, firstPiece: 7, pieceCount: 1, arrival: 40, time: 43 },
    ])
    expect(result.events.map(event => event.cycle)).toEqual([1, 1, 2, 2, 3, 3])
    expect(result.outputs.map(output => output.time)).toEqual([3, 3, 3, 23, 23, 23, 43])
    expect(result.mean).toBe(10)
    expect(result.steady).toMatchObject({ value: 20 / 3, period: 20, count: 3, cycleCount: 1, intervals: [20] })
    expect(result.capacity?.value).toBe(2 / 3)
    expect(result.outputs.map(output => cycleTimeArrivalTime(output.piece, config.feed, config.feedQuantity)))
      .toEqual([0, 0, 0, 20, 20, 20, 40])
  })

  it('按实际设备负载计算受产能限制的单件节拍', () => {
    const result = run(scheme([step('工装', 7), step('检测', 2, ['工装'], { resources: ['工装'] })], {
      quantity: 5, feed: 7, feedQuantity: 3,
    }))
    expect(result.outputs.map(output => output.time)).toEqual([9, 9, 9, 18, 18])
    expect(result.mean).toBe(9 / 2)
    expect(result.steady?.value).toBe(3)
    expect(result.capacity?.value).toBe(3)
  })

  it('多工位按循环并行并对公用模块记录跨循环等待', () => {
    const config = scheme([step('检测', 6)], { quantity: 5, feed: 0, feedQuantity: 3, stations: 2 })
    const parallel = run(config)
    expect(parallel.cycles.map(cycle => [cycle.cycle, cycle.station, cycle.time])).toEqual([[1, 1, 6], [2, 2, 6]])
    expect(parallel.steady).toMatchObject({ value: 1, period: 6, count: 6, cycleCount: 2, intervals: [0, 6] })
    const shared = run({ ...config, sharedResources: ['检测'] })
    expect(shared.cycles.map(cycle => [cycle.cycle, cycle.station, cycle.time])).toEqual([[1, 1, 6], [2, 2, 12]])
    expect(shared.conflicts).toMatchObject([{ cycle: 2, blockerCycle: 1, start: 0, end: 6 }])
    expect(shared.capacity?.value).toBe(2)
  })

  it('零间隔时循环可同时到料且投料数量须为有效整数', () => {
    const steps = [step('检测', 2)]
    const immediate = run(scheme(steps, { quantity: 3, feed: 0, feedQuantity: 2 }))
    expect(immediate.cycles.map(cycle => [cycle.arrival, cycle.time])).toEqual([[0, 2], [0, 4]])
    const large = run(scheme(steps, { quantity: 3, feed: 2 * maxCycleTimeJobs, feedQuantity: maxCycleTimeJobs }))
    expect(large.outputs.map(output => output.time)).toEqual([2, 2, 2])
    expect(large.steady).toMatchObject({ value: 2, count: maxCycleTimeJobs, cycleCount: 1, intervals: [2 * maxCycleTimeJobs] })
    for (const feedQuantity of [0, -1, 1.5, '', '0x2', maxCycleTimeJobs + 1]) {
      expect(validate(scheme(steps, { feedQuantity })).map(issue => issue.message)).toContain('投料数量须为 1–150000 的整数')
    }
  })

  it('大投料数量无需逐件重复模拟工序', () => {
    const result = run(scheme([step('上料', 2), step('检测', 1, ['上料'])], {
      quantity: 2051, feed: 5000, feedQuantity: 2050,
    }))
    expect(result.cycles.map(cycle => cycle.pieceCount)).toEqual([2050, 1])
    expect(result.events).toHaveLength(4)
    expect(result.outputs.at(-1)?.time).toBe(5003)
    expect(result.steady).toMatchObject({ value: 5000 / 2050, period: 5000, count: 2050, cycleCount: 1, intervals: [5000] })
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
