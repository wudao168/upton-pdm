import { expect, it } from 'vitest'
import { conversionRows, remainingWork, duration, type ConversionProgress } from '../src/conversionProgress'
import type { ReleasePreviewItemResult } from '../src/types'
const items = ['a','b','c','d'].map(documentId => ({ documentId, format: 'Pdf', fileName: documentId, succeeded: false } as ReleasePreviewItemResult))
const info: ConversionProgress = { id:'one', projectId:'a', number:'R', previewAttempts:0, maxAttempts:5, canRetry:false,
  previewState:'Running', entries:[{ id:'1', server:'主机一', started:'2026-12-14', message:'处理中',
    documents:['a','b','c','d'], durationMs:{a:1000,b:2000,c:3000}, progress:{a:'成功',b:'成功',c:'成功',d:'处理中'} }] }
it('区分主机结果、交付和实际执行的文件', () => {
  const rows = conversionRows(items,info)
  expect(rows.map(r => r.state)).toEqual(['待回传','待回传','待回传','转换中'])
  expect(remainingWork(rows)).toBe(2000)
  expect(remainingWork(rows.slice(1))).toBeUndefined()
  expect(duration(-10)).toBe('—')
  expect(conversionRows([{ ...items[0], succeeded:true }],info)[0].state).toBe('已交付')
})
it('跨轮重试只认本轮状态，等待主机期间不误报正在转换', () => {
  const previous = { ...info.entries[0], id:'older', errors:{ d:'打开失败' } }
  const rows = conversionRows(items,{ ...info, previewState:'WaitingForServer', entries:[info.entries[0],previous] })
  expect(rows[3].state).toBe('等待主机')
  expect(rows[3].history).toHaveLength(2)
  expect(remainingWork(rows)).toBeUndefined()
  expect(conversionRows(items,{...info, entries:[]})[0].state).toBe('待确认')
})
