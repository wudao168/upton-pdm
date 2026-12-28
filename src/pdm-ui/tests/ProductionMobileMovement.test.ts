import { readFileSync } from 'node:fs'
import { flushPromises } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const script = readFileSync('public/production-app/app.js', 'utf8')
const html = readFileSync('public/production-app/index.html', 'utf8')
const session = { username: 'operator', activeCompanyId: 'company', permissions: [] }
const lotA = 'aa111111-1', lotB = 'bb222222-2'
const movement = (lotId: string, quantity: number, kind = 'Start') => ({
  lotId, kind, remainingQuantity: quantity, label: kind === 'Start' ? '生产接收' : '取消需求', workstationId: 'station',
})
const first = movement(lotA, 9), second = movement(lotB, 3)
const cancelA = movement(lotA, 9, 'Cancelled')
const cancelB = { ...movement(lotB, 3, 'Cancelled'), pausedQuantity: 2 }
const release = {
  flowStatus: 'Active', projectCode: 'TEST', packageNumber: 'RP-TEST', releasePackageId: 'release',
  line: { drawingNumber: 'D01', name: '支座', unit: '件', requiredQuantity: 12 },
  lots: [{ id: lotA, quantity: 9 }, { id: lotB, quantity: 3 }],
  actions: [first, second, cancelA, cancelB],
}
let doc: Document
let page: { productionScan(code: string): Promise<void> }
let status: string, actions: typeof release.actions
const post = vi.fn()
const rejected = { status: 400, data: { code: 'production_tracking_inactive', message: '整包已暂停。', flowStatus: 'Paused' } }
const oldError = { status: 400, data: { title: '制造跟踪已停止。' } }
const offline = { status: 503, data: { message: '网络连接中断。' } }
const accept = (body: object) => ({ status: 200, data: body })
const get = <T extends HTMLElement = HTMLInputElement>(selector: string) => doc.querySelector<T>(selector)!
const action = (name: string) => get<HTMLButtonElement>('[data-act="' + name + '"]')
async function click(name: string) {
  expect(action(name)?.disabled, name).toBe(false)
  action(name).click()
  await flushPromises()
}
function pending() {
  return Object.keys(localStorage).filter(k => k.startsWith('production.pending.'))
    .map(k => JSON.parse(localStorage.getItem(k)!))
}
async function request(path: string, body?: string) {
  if (path.endsWith('/login')) return accept(session)
  if (path.endsWith('/session')) return accept({ displayName: '扫码员' })
  if (path.endsWith('/movements')) return await post(JSON.parse(body!))
  if (path.includes('/scan?')) {
    const code = path.split('=')[1]
    return accept([{ releasePackageId: 'release', lineId: 'line', lotId: code === 'drawing' ? null : code }])
  }
  if (path.endsWith('?lineId=line')) return accept({ ...release, flowStatus: status, actions })
  throw new Error(path)
}
async function start(native = false) {
  // Use the shipped ES2017 boot script and DOM; isolate global event handlers between app restarts.
  doc = new DOMParser().parseFromString(html, 'text/html')
  const host = {
    crypto: window.crypto, addEventListener: vi.fn(),
    productionNativeResult: vi.fn(), productionScan: vi.fn(),
    ProductionNative: native ? {
      server: () => 'http://local.test', setServer: vi.fn(),
      async request(id: string, path: string, _method: string, body: string) {
        const reply = await request(path, body)
        host.productionNativeResult(id, reply.status, JSON.stringify(reply.data))
      },
    } : undefined,
  }
  page = host
  const fetchApi = async (path: string, init: RequestInit) => {
    sent.push({ method: init.method, contentType: new Headers(init.headers).get('Content-Type') })
    const result = await request(path, init.body as string)
    return { status: result.status, text: async () => JSON.stringify(result.data) }
  }
  new Function('window', 'document', 'fetch', 'setInterval', 'setTimeout', script)(host, doc, fetchApi, vi.fn(), vi.fn())
  get('#username').value = session.username
  await click('login')
}
const sent: {method?: string, contentType: string | null}[] = []
beforeEach(() => {
  sent.length = 0
  localStorage.clear()
  session.activeCompanyId = 'company'
  status = 'Active'
  actions = release.actions
  post.mockReset().mockImplementation(accept)
})
afterEach(() => localStorage.clear())

describe('生产执行 PDA 的批次与待核对操作', () => {
  it('网页端登录发送 JSON，读取会话和扫码数据时不声明空的 JSON 请求体', async () => {
    await start(false)
    await page.productionScan(lotB)
    expect(sent[0]).toEqual({ method: 'POST', contentType: 'application/json' })
    const reads = sent.filter(item => item.method === 'GET')
    expect(reads.length).toBeGreaterThanOrEqual(3)
    expect(reads.every(item => item.contentType === null)).toBe(true)
  })
  it('只操作扫码绑定的第二批，保留本批暂停优先抵扣提示', async () => {
    await start(true)
    await page.productionScan(lotB)
    await click('more')
    await click('page:controls')
    await click('control:Cancelled')
    expect(get<HTMLSelectElement>('#control-choice').options).toHaveLength(1)
    expect(get('#control-choice').textContent).toContain('优先扣减已暂停 2')
    expect(get('#control-quantity').value).toBe('3')
    get('#control-reason').value = '测试取消'
    await click('control-confirm')
    expect(get('#overlay').textContent).toContain('bb222222')
    await click('control-submit')
    expect(post).toHaveBeenCalledWith(expect.objectContaining({ lotId: lotB, quantity: 3, kind: 'Cancelled' }))
  })
  it('扫码批次没有异常操作时不借用同一物料其他批次的权限和数量', async () => {
    actions = [first, cancelA]
    await start()
    await page.productionScan(lotB)
    expect(get('.summary').textContent).toContain('批次数量 3 件')
    await click('more')
    expect(action('page:controls').disabled).toBe(true)
  })
  it('图纸码有多个批次时必须明确选择，未选择时不默认第一批', async () => {
    await start()
    await page.productionScan('drawing')
    await click('more')
    await click('page:controls')
    await click('control:Cancelled')
    const select = get<HTMLSelectElement>('#control-choice')
    expect(select.value).toBe('')
    expect(select.textContent).toContain('bb222222')
    get('#control-quantity').value = '1'
    get('#control-reason').value = '取消'
    await click('control-confirm')
    expect(get('#notice').textContent).toContain('请选择批次')
    expect(action('control-submit')).toBeNull()
    select.value = '1'
    select.dispatchEvent(new Event('change', { bubbles: true }))
    expect(get('#control-quantity').value).toBe('3')
  })
  it.each(['Paused', 'Offline', 'Cancelled'])('旧页提交确定被 %s 拒绝后立即只读，其他批次可继续', async flow => {
    await start()
    await page.productionScan(lotB)
    status = flow
    post.mockResolvedValueOnce({ ...rejected, data: { ...rejected.data, flowStatus: flow } })
    await click('submit')
    expect(pending()).toHaveLength(0)
    expect(get('.feedback').textContent).toContain('仅可查看')
    expect(action('submit').disabled).toBe(true)
    expect(get('#notice').hidden).toBe(false)
    status = 'Active'
    await page.productionScan(lotA)
    expect(get('#notice').hidden).toBe(true)
    expect(get('#notice').textContent).toBe('')
    await click('submit')
    expect(post).toHaveBeenCalledTimes(2)
    expect(post.mock.calls[1][0].lotId).toBe(lotA)
  })
  it('旧版接口首次明确拒绝后清除待核对记录，刷新时恢复线上办理', async () => {
    await start()
    await page.productionScan(lotB)
    status = 'Offline'
    post.mockResolvedValueOnce(oldError)
    await click('submit')
    expect(pending()).toHaveLength(0)
    status = 'Active'
    await click('more')
    await click('refresh')
    expect(action('submit').disabled).toBe(false)
    await click('submit')
    expect(post.mock.calls[0][0].requestId).not.toBe(post.mock.calls[1][0].requestId)
  })
  it('网络中断后重启仍按原编号核对，旧版拒绝不丢掉未知回执，明确未执行才释放', async () => {
    await start(true)
    await page.productionScan(lotA)
    post.mockResolvedValueOnce(offline).mockResolvedValueOnce(oldError).mockResolvedValueOnce(rejected)
    await click('submit')
    const original = post.mock.calls[0][0]
    expect(pending()[0].input).toEqual(original)
    await start(true)
    await click('retry')
    expect(pending()[0].input).toEqual(original)
    expect(get('#overlay').textContent).toContain('待核对')
    await click('retry')
    expect(post.mock.calls).toEqual([[original], [original], [original]])
    expect(pending()).toHaveLength(0)
  })
  it('回执丢失后转线下，核对成功和当前只读状态都要能看到', async () => {
    await start()
    await page.productionScan(lotA)
    post.mockResolvedValueOnce(offline)
    await click('submit')
    status = 'Offline'
    await click('retry')
    expect(get('.feedback').textContent).toContain('未重复计数')
    expect(get('.feedback').textContent).toContain('已转线下执行')
    expect(action('submit').disabled).toBe(true)
    expect(pending()).toHaveLength(0)
  })
  it('已办理但丢回执，核对原批次不能把后来扫码的另一批标为完成', async () => {
    await start()
    await page.productionScan(lotA)
    post.mockRejectedValueOnce(new Error('disconnected'))
    await click('submit')
    await click('close')
    await page.productionScan(lotB)
    await click('submit')
    await click('retry')
    expect(post.mock.calls[1]).toEqual(post.mock.calls[0])
    expect(pending()).toHaveLength(0)
    expect(action('submit').textContent).toBe('确认流转')
    await click('submit')
    expect(post.mock.calls[2][0].lotId).toBe(lotB)
  })
  it('升级前的挂单继续核对原请求，回执错批时不清记录', async () => {
    const input = { lotId: lotA, quantity: 1, kind: 'Start', requestId: 'previous-id' }
    localStorage.setItem('production.pending.operator', JSON.stringify({ releaseId: 'release', lineId: 'line', input }))
    await start()
    expect(get('#overlay').textContent).toContain('aa111111')
    post.mockResolvedValueOnce(accept({ ...input, lotId: lotB }))
    await click('retry')
    expect(pending()[0].input).toEqual(input)
    await click('retry')
    expect(post.mock.calls).toEqual([[input], [input]])
    expect(pending()).toHaveLength(0)
  })
  it('同账号换公司后不带出、重发或清除其他公司的挂单', async () => {
    await start(true)
    await page.productionScan(lotA)
    post.mockResolvedValueOnce(offline)
    await click('submit')
    const original = pending()[0]
    session.activeCompanyId = 'other'
    await start(true)
    expect(action('retry')).toBeNull()
    await page.productionScan(lotB)
    await click('submit')
    expect(pending()).toEqual([original])
    session.activeCompanyId = 'company'
    await start(true)
    await click('retry')
    expect(post.mock.calls[2][0]).toEqual(original.input)
    expect(pending()).toHaveLength(0)
  })
  it('异常取消在核对期间被整包冻结时，不留可误触的确认弹窗', async () => {
    await start(true)
    await page.productionScan(lotB)
    await click('more')
    await click('page:controls')
    await click('control:Cancelled')
    get('#control-reason').value = '暂停后取消'
    await click('control-confirm')
    status = 'Paused'
    post.mockResolvedValueOnce(rejected)
    await click('control-submit')
    expect(pending()).toHaveLength(0)
    expect(get('#overlay').hidden).toBe(true)
    expect(get('.feedback').textContent).toContain('已整包暂停')
    await click('more')
    expect(action('page:controls').disabled).toBe(true)
  })
})
