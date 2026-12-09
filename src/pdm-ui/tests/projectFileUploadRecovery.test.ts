import { afterEach, describe, expect, it, vi } from 'vitest'
import { uploadProjectFile } from '../src/api'

const uncertainResult = '暂未收到项目文件提交结果，请恢复网络后刷新文件列表，确认版本再上传。'
const sessionPath = '/api/project-file-uploads/upload-fixture'
const savedFile = { id: 'saved-file' }
const notFound = () => Response.json({ message: '上传会话不存在。' }, { status: 404 })

function uploadFixture(responses: Array<Response | Error>, chunkFailure = false) {
  const operations: string[] = []
  const bytes = new Uint8Array([1, 2, 3])
  const file = { name: '验收.txt', size: bytes.byteLength, arrayBuffer: async () => bytes.buffer, slice: () => new Blob([bytes]) } as File
  vi.stubGlobal('fetch', vi.fn(async (url: string, init: RequestInit) => {
    const pathname = new URL(url, 'http://localhost').pathname
    operations.push(`${init.method} ${pathname}`)
    if (pathname.endsWith('/file-uploads')) return Response.json({ id: 'upload-fixture', chunkSize: 4 })
    if (pathname.endsWith('/chunks/0')) return new Response(null, { status: chunkFailure ? 500 : 204 })
    if (init.method === 'DELETE') return new Response(null, { status: 204 })
    const response = responses.shift()
    if (!response || response instanceof Error) throw response ?? new Error('发生额外提交请求')
    return response
  }))
  return { operations, upload: () => uploadProjectFile('project-fixture', 'folder-fixture', file, 'session-fixture') }
}

afterEach(() => vi.unstubAllGlobals())

describe('项目文件提交回执', () => {
  it('正常提交只发送一次', async () => {
    const fixture = uploadFixture([Response.json(savedFile)])
    await expect(fixture.upload()).resolves.toMatchObject(savedFile)
    expect(fixture.operations.slice(1)).toEqual([`PUT ${sessionPath}/chunks/0`, `POST ${sessionPath}/complete`])
  })

  it.each([
    ['连接中断', () => new TypeError('connection lost')],
    ['返回空回执', () => new Response(null, { status: 200 })],
    ['返回不可读回执', () => new Response('{', { status: 200 })],
    ['返回服务错误', () => Response.json({}, { status: 503 })],
  ])('提交%s后只重试原会话', async (_label, firstResponse) => {
    const fixture = uploadFixture([firstResponse(), Response.json(savedFile)])
    await expect(fixture.upload()).resolves.toMatchObject(savedFile)
    expect(fixture.operations.slice(1)).toEqual([
      `PUT ${sessionPath}/chunks/0`, `POST ${sessionPath}/complete`, `POST ${sessionPath}/complete`,
    ])
  })

  it('首次提交404保留服务端说明', async () => {
    const fixture = uploadFixture([notFound()])
    await expect(fixture.upload()).rejects.toMatchObject({ status: 404, message: '上传会话不存在。' })
    expect(fixture.operations.slice(1)).toEqual([`PUT ${sessionPath}/chunks/0`, `POST ${sessionPath}/complete`])
  })

  it('提交连接中断后旧服务找不到回执，提示用户确认现有版本', async () => {
    const fixture = uploadFixture([new TypeError('connection lost'), notFound()])
    await expect(fixture.upload()).rejects.toMatchObject({ status: 0, message: uncertainResult })
    expect(fixture.operations.slice(1)).toEqual([
      `PUT ${sessionPath}/chunks/0`, `POST ${sessionPath}/complete`, `POST ${sessionPath}/complete`,
    ])
  })

  it('分块失败发生在提交前，仍清理当前暂存会话', async () => {
    const fixture = uploadFixture([], true)
    await expect(fixture.upload()).rejects.toMatchObject({ status: 500 })
    expect(fixture.operations.slice(1)).toEqual([`PUT ${sessionPath}/chunks/0`, `DELETE ${sessionPath}`])
  })
})
