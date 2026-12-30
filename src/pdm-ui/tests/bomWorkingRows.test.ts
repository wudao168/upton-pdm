import { afterEach, describe, expect, it, vi } from 'vitest'
import { listMaterialPage, loadBomSummary, saveBom } from '../src/api'
import type { BomItem } from '../src/types'

const material: BomItem = { sequence: 1, drawingNumber: 'M1', name: '按钮', quantity: 1, unit: '001', revision: 'W1', complete: true }
const ok = (body: unknown) => new Response(JSON.stringify(body), { status: 200 })
const failure = (status: number) => new Response(JSON.stringify({ title: '读取失败' }), { status })

describe('BOM 工作版读取与保存', () => {
  afterEach(() => vi.unstubAllGlobals())

  it.each(['Standard', 'NonStandard', 'Electrical'] as const)('%s 空表首行与后续汇总编辑分别提交对应的工作版', async kind => {
    const first = { ...material, id: 'row1', isComplete: true, summaryItemIds: ['row1'] }
    const fetcher = vi.fn()
      .mockResolvedValueOnce(ok({ items: [], editBase: 'initial' }))
      .mockResolvedValueOnce(ok({ items: [first], draft: null, editBase: 'afterAdd', createdIds: ['row1'] }))
      .mockResolvedValueOnce(ok({ items: [first], draft: null, editBase: 'afterUpdate', createdIds: [] }))
    vi.stubGlobal('fetch', fetcher)
    const initial = await loadBomSummary('project', kind, 'token')
    const added = await saveBom('project', kind, [material], 'token', initial.editBase)
    const updated = await saveBom('project', kind, added.items, 'token', added.items.editBase)
    expect(added.items.createdIds).toEqual(['row1'])
    expect(updated.items.editBase).toBe('afterUpdate')
    expect(initial.editBase).toBe('initial')
    for (const [, init] of fetcher.mock.calls) expect(new Headers(init.headers).get('X-UPLM-Bom-Edit')).toBe('1')
    expect(fetcher.mock.calls.slice(1).map(([, init]) => JSON.parse(init.body).editBase)).toEqual(['initial', 'afterAdd'])
  })

  it('兼容数组响应，读取失败至多重试一次，冲突不会自动重提', async () => {
    const fetcher = vi.fn().mockResolvedValueOnce(failure(500)).mockResolvedValueOnce(ok([])).mockResolvedValueOnce(failure(409))
    vi.stubGlobal('fetch', fetcher)
    expect(await loadBomSummary('p', 'Standard', 't')).toEqual([])
    await expect(saveBom('p', 'Standard', [], 't', 'stale')).rejects.toMatchObject({ status: 409 })
    expect(fetcher).toHaveBeenCalledTimes(3)
  })

  it('权限失败和已取消的选料请求不重试', async () => {
    const controller = new AbortController()
    const fetcher = vi.fn().mockResolvedValueOnce(failure(403)).mockImplementationOnce(async () => {
      controller.abort()
      return failure(500)
    })
    vi.stubGlobal('fetch', fetcher)
    await expect(loadBomSummary('p', 'Standard', 't')).rejects.toMatchObject({ status: 403 })
    await expect(listMaterialPage('t', { picker: { type: 'bomReference', kind: 'Standard' } }, controller.signal)).rejects.toThrow()
    expect(fetcher).toHaveBeenCalledTimes(2)
  })
})
