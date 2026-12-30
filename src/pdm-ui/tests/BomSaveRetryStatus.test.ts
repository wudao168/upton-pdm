import { createSSRApp, h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { afterEach, expect, it, vi } from 'vitest'
import * as api from '../src/api'
import { usePdmWorkspace } from '../src/composables/usePdmWorkspace'

async function setup() {
  let workspace!: ReturnType<typeof usePdmWorkspace>
  await renderToString(createSSRApp({ setup() { workspace = usePdmWorkspace(); return () => h('div') } }))
  return workspace
}
afterEach(() => vi.restoreAllMocks())

it.each([
  { status: 503, message: '保存服务暂不可用，请重试。', retry: true },
  { status: 503, message: 'BOM 服务暂时不可用，请稍后再试。', retry: true },
  { status: 503, message: '数据库暂时无法响应，操作结果尚未确认。请先保留当前修改，核对最新数据后再操作。', retry: false },
  { status: 503, message: 'PLM API请求失败（503）', retry: false },
  { status: 503, message: '保存服务暂不可用，请重试。结果尚未确认。', retry: false },
  { status: 0, message: 'BOM保存等待超时，服务端保存结果尚未确认。', retry: false },
  { status: 401, message: '请重新登录', retry: false },
  { status: 403, message: '权限已撤销', retry: false },
  { status: 409, message: '版本冲突', retry: false },
  { status: 422, message: '校验未通过', retry: false },
  { status: 500, message: '保存服务暂不可用，请重试。', retry: false },
])('BOM 保存按接口状态 $status 和明确结果决定是否允许自动重试 $message', async ({ status, message, retry }) => {
  const workspace = await setup()
  const error = new api.PdmApiError(message, status)
  vi.spyOn(api, 'saveBom').mockRejectedValueOnce(error).mockResolvedValueOnce({ items: [], draftVersion: null })
  await expect(workspace.saveBomItems('Standard', [], 'base-A')).rejects.toBe(error)
  expect(workspace.bomSaveRetryable.value).toBe(retry)
  await workspace.saveBomItems('Standard', [], 'base-A')
  expect(workspace.bomSaveRetryable.value).toBe(false)
})

it('保存已提交，读取版本时返回 503 也不能再次提交', async () => {
  const workspace = await setup()
  workspace.project.value = { ...workspace.project.value, id: 'P1' }
  const error = new api.PdmApiError('服务暂时不可用，请重试。', 503)
  const write = vi.spyOn(api, 'saveBom').mockResolvedValueOnce({ items: [] })
  vi.spyOn(api, 'listBomVersions').mockRejectedValueOnce(error)
  vi.spyOn(api, 'listBomBaselines').mockResolvedValueOnce([])
  await expect(workspace.saveBomItems('Standard', [], 'base-A')).rejects.toBe(error)
  expect(workspace.bomSaveRetryable.value).toBe(false)
  expect(write).toHaveBeenCalledTimes(1)
})

it('切换项目后，旧项目的 503 不开启新项目的重试', async () => {
  const workspace = await setup()
  workspace.project.value = { ...workspace.project.value, id: 'P1' }
  const error = new api.PdmApiError('保存服务暂不可用，请重试。', 503)
  vi.spyOn(api, 'saveBom').mockRejectedValueOnce(error)
  const saving = workspace.saveBomItems('Standard', [], 'base-A')
  workspace.project.value = { ...workspace.project.value, id: 'P2' }
  await expect(saving).rejects.toBe(error)
  expect(workspace.bomSaveRetryable.value).toBe(false)
})

it('不识别的业务错误码优先于可重试文案', async () => {
  const workspace = await setup()
  const error = new api.PdmApiError('保存服务暂不可用，请重试。', 503, 'unknown_outcome')
  vi.spyOn(api, 'saveBom').mockRejectedValueOnce(error)
  await expect(workspace.saveBomItems('Standard', [], 'base-A')).rejects.toBe(error)
  expect(workspace.bomSaveRetryable.value).toBe(false)
})
