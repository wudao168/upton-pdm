import { readFileSync } from 'node:fs'
import { flushPromises } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// The same ES2017 script runs in the installed WebView and the phone scan page.
const script = readFileSync('public/production-app/quality.js', 'utf8')
const task = {
  projectId: 'project', projectCode: 'P001', drawingNumber: 'D01', route: 'External', partName: '滑轨',
  releasePackageId: 'release', lotId: 'lot', workstationId: 'station', workstationName: '质检台', remainingQuantity: 10, unit: '件',
}
const template = {
  id: 'template', version: 2, kind: 'assembly', name: '装配标准', station: '组装站',
  items: [
    { name: '平行度', type: 'max', max: 0.05, unit: 'mm' },
    { name: '偏移量', type: 'range', min: -1, max: 1, unit: 'mm' },
    { name: '托盘一致性', type: 'spread', max: 0.1, unit: 'mm' },
    { name: '紧固', type: 'check' },
  ],
}
const page = { canAssemble: true, canIncoming: true, canReportIssue: true, templates: [template], records: [] }
const prefix = '/api/production-mobile/inspections'
const api = vi.fn()
const onClose = vi.fn()
let handle: { destroy(): void; back(): void }
let root: ShadowRoot
function get<T extends HTMLElement = HTMLInputElement>(selector: string) { return root.querySelector<T>(selector)! }
function fill(selector: string, value: string) {
  const el = get(selector)
  el.value = value
  el.dispatchEvent(new Event('input', { bubbles: true }))
  el.dispatchEvent(new Event('change', { bubbles: true }))
}
async function click(action: string) { get('[data-do="' + action + '"]').click(); await flushPromises() }
async function open(kind = 'assembly', fromScan = false) {
  const ui = (window as unknown as { ProductionInspection: { open(opts: unknown): typeof handle } }).ProductionInspection
  handle = ui.open({ api, onClose, uuid: () => 'operation', kind, task: fromScan ? task : undefined })
  await flushPromises()
  root = document.querySelector('.production-inspection-host')!.shadowRoot!
}
beforeEach(() => {
  api.mockReset()
  onClose.mockClear()
  new Function(script)()
})
afterEach(() => { handle?.destroy(); vi.unstubAllGlobals() })
describe('手机与安卓生产执行共用检验表单', () => {
  it('待检列表只读选择，同一批次按实际数量检验，返工须填写原因', async () => {
    api.mockResolvedValueOnce([task]).mockResolvedValueOnce(page).mockResolvedValueOnce({ id: 'saved', quantity: 7, failedQuantity: 2 })
    await open('incoming')
    expect(api).toHaveBeenNthCalledWith(1, prefix + '/incoming')
    fill('#search', '其他项目')
    expect(root.textContent).toContain('没有匹配项')
    fill('#search', '滑轨')
    await click('row:0')
    expect(api).toHaveBeenNthCalledWith(2, prefix + '/projects/project?mobile=true')
    fill('#quantity', '7')
    fill('#failed', '2')
    fill('#disposition', 'rework')
    await click('submit')
    expect(get('#error').textContent).toContain('不合格原因')
    fill('#remark', '有毛刺')
    await click('submit')
    expect(api).toHaveBeenLastCalledWith(prefix + '/projects/project/records', 'POST', expect.objectContaining({
      quantity: 7, failedQuantity: 2, lotId: 'lot', workstationId: 'station', releasePackageId: 'release',
      templateId: null, values: [], disposition: 'rework', remark: '有毛刺', mobile: true
    }))
    expect(root.textContent).toContain('合格待领料 5')
    await click('finish')
    expect(onClose).toHaveBeenCalledWith(expect.objectContaining({ id: 'saved' }))
  })
  it('扫批次直接进入模板，超差、缺少必填附件和无异常上报权限均不能放行', async () => {
    const incoming = { ...template, kind: 'incoming', items: [{ ...template.items[0], attachmentRequired: true }] }
    api.mockResolvedValueOnce({ ...page, templates: [incoming], canReportIssue: false })
    await open('incoming', true)
    fill('#item0 input[type=text]', '0.02')
    await click('submit')
    expect(get('#error').textContent).toContain('添加附件')
    const input = get('#item0 input[type=file]')
    Object.defineProperty(input, 'files', { value: [new File(['report'], '报告.pdf')] })
    input.dispatchEvent(new Event('change', { bubbles: true }))
    await vi.waitFor(() => expect(root.textContent).toContain('报告.pdf'))
    fill('#item0 input[type=text]', '0.06')
    await click('submit')
    expect(get('#error').textContent).toContain('填写不合格数')
    fill('#failed', '1')
    await click('submit')
    expect(get('#error').textContent).toContain('无权')
    expect(api).toHaveBeenCalledTimes(1)
  })
  it('装配四种判定，异常自动返工，网络重试使用相同请求，问题关联待办不重复提交', async () => {
    api.mockResolvedValueOnce([{ id: 'project', code: 'P001', name: '设备' }]).mockResolvedValueOnce(page)
      .mockRejectedValueOnce(new Error('network down')).mockResolvedValueOnce({ id: 'saved', qualified: false, issuePending: true })
    await open()
    await click('row:0')
    fill('#item0 input[type=text]', '0.05')
    fill('#item1 input[type=text]', '-1')
    fill('#item2 input[type=text]', '0.2，0.3')
    expect(get('#item2 output').textContent).toBe('极差 0.1 · 合格')
    get('#item3 [value=fail]').click()
    fill('#remark', '螺栓松动')
    await click('submit')
    expect(get('#fields').hasAttribute('disabled')).toBe(true)
    expect(api.mock.calls[2][2]).toMatchObject({ kind: 'assembly', requestId: 'operation', templateVersion: 2, failedQuantity: 1, disposition: 'rework', releasePackageId: null })
    await click('submit')
    expect(api.mock.calls[3][2]).toEqual(api.mock.calls[2][2])
    expect(root.textContent).toContain('质量问题待关联')
    expect(root.querySelector('[data-do=submit]')).toBeNull()
  })
  it('复检保留原模板的合格值，仅重填不合格项', async () => {
    const original = {
      id: 'first', kind: 'assembly', createdAt: '2026-12-11', template, station: template.station,
      qualified: false, disposition: 'rework', failedQuantity: 1, values: [
        { numbers: [0.03], passed: null, qualified: true }, { numbers: [0.4], passed: null, qualified: true },
        { numbers: [1, 1], passed: null, qualified: true }, { numbers: [], passed: false, qualified: false },
      ],
    }
    api.mockResolvedValueOnce([{ id: 'project', code: 'P001', name: '设备' }]).mockResolvedValueOnce({ ...page, records: [original] }).mockResolvedValueOnce({ id: 'saved', qualified: true })
    await open()
    await click('row:0')
    fill('#template', 'r0')
    expect(root.querySelector('#item0 input')).toBeNull()
    get('#item3 [value=pass]').click()
    await click('submit')
    expect(api.mock.calls[2][2]).toMatchObject({ originalId: 'first', quantity: 1, failedQuantity: 0 })
    expect(api.mock.calls[2][2].values[0]).toEqual({ numbers: [0.03], passed: null, files: [] })
    expect(api.mock.calls[2][2].values[3]).toEqual({ numbers: [], passed: true, files: [] })
  })
  it('退出或会话失效时关闭相机，Android 仅启用视频采集', async () => {
    const stop = vi.fn()
    const getUserMedia = vi.fn().mockResolvedValue({ getTracks: () => [{ stop }] })
    vi.stubGlobal('ProductionNative', {})
    vi.stubGlobal('navigator', { mediaDevices: { getUserMedia } })
    api.mockResolvedValueOnce(page)
    await open('incoming', true)
    await click('photo')
    expect(getUserMedia).toHaveBeenCalledWith(expect.objectContaining({ audio: false }))
    handle.destroy()
    expect(stop).toHaveBeenCalledOnce()
  })
})
