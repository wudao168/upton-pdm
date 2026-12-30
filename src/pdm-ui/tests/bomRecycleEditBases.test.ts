import { afterEach, describe, expect, it, vi } from 'vitest'
import { batchDeleteBomItems, batchRestoreBomItems, loadBomSummary, permanentlyDeleteManualBomItems } from '../src/api'

describe('BOM 回收站版本检查', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('从四个分类原始读取结果传递工作版，删除、恢复和彻底删除前不刷新基准', async () => {
    const kinds = ['Standard', 'NonStandard', 'Electrical', 'Unclassified'] as const
    const fetcher = vi.fn()
    for (const kind of kinds) fetcher.mockResolvedValueOnce(new Response(JSON.stringify({ items: [], editBase: kind + '-original' })))
    fetcher.mockImplementation(async () => new Response('[]'))
    vi.stubGlobal('fetch', fetcher)
    const versions = Object.fromEntries(await Promise.all(kinds.map(async kind => {
      const result = await loadBomSummary('p', kind, 't')
      return [kind, result.editBase]
    })))
    await batchDeleteBomItems('p', ['1', '2'], '重复', 't', versions)
    await batchRestoreBomItems('p', ['1'], 'Original', 't', versions)
    await permanentlyDeleteManualBomItems('p', ['2'], 't', versions)
    expect(fetcher).toHaveBeenCalledTimes(7)
    expect(Object.keys(versions)).toEqual(kinds)
    for (const [, init] of fetcher.mock.calls.slice(0, 4)) expect(new Headers(init.headers).get('X-UPLM-Bom-Edit')).toBe('1')
    for (const [, init] of fetcher.mock.calls.slice(4)) {
      expect(init.method).toBe('POST')
      expect(JSON.parse(init.body).editBases).toEqual(versions)
    }
  })

  it('版本冲突不自动刷新和重试，旧调用仍兼容', async () => {
    const fetcher = vi.fn()
      .mockResolvedValueOnce(new Response(JSON.stringify({ message: '版本冲突' }), { status: 409 }))
      .mockResolvedValueOnce(new Response('[]'))
    vi.stubGlobal('fetch', fetcher)
    await expect(batchDeleteBomItems('p', ['1'], '', 't', { Standard: 'old' })).rejects.toMatchObject({ status: 409 })
    expect(fetcher).toHaveBeenCalledTimes(1)
    await batchRestoreBomItems('p', ['1'], 'Original', 't')
    expect(JSON.parse(fetcher.mock.calls[1]![1].body)).toEqual({ itemIds: ['1'], mode: 'Original' })
  })
})
