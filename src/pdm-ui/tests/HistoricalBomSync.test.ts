import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'
import ElementPlus, { ElMessageBox, ElSelect } from 'element-plus'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { strFromU8, unzipSync } from 'three/examples/jsm/libs/fflate.module.js'
import HistoricalBomSync from '../src/components/HistoricalBomSync.vue'
import { defaultFilters, filterHistory, historyWorkbook, type HistoryEntry } from '../src/historyBomWorkspace'
import type { HistoryBomJob, HistoryBomRow, HistoryBomTarget } from '../src/api'

const api = vi.hoisted(() => ({
  historyBomTargets: vi.fn(), readHistoryBomJob: vi.fn(), startHistoryBomJob: vi.fn(), controlHistoryBomJob: vi.fn(),
  previewHistoryBomChoice: vi.fn(), checkHistoryBomProtection: vi.fn(), downloadGeneratedFile: vi.fn(),
}))
vi.mock('../src/api', () => api)
beforeEach(() => {
  api.readHistoryBomJob.mockResolvedValue({ job: null })
  api.historyBomTargets.mockResolvedValue({ batchSize: 60, projects: [project(1)] })
})
afterEach(() => { vi.restoreAllMocks(); vi.resetAllMocks(); vi.useRealTimers() })

function project(n: number): HistoryBomTarget {
  return { projectId: 'id' + n, projectCode: 'P' + (701790 + n), name: '测试' + n, division: n % 2 ? 'T1' : 'T2',
    date: '2026-12-26', orderDate: n % 2 ? '2024-01-01' : null, parentProjectId: n === 1 ? null : 'id1', hasChildren: n === 1 }
}
function row(n: number, state: HistoryBomRow['state'] = 'ready'): HistoryBomRow {
  return { ...project(n), codes: { Master: '03020004716' }, current: {}, count: 1, stamp: 'stamp' + n, state, message: '历史项目核对结果' }
}
function job(rows: HistoryBomRow[], extra: Partial<HistoryBomJob> = {}) {
  return { job: { id: 'job', companyId: 'company', projectId: 'id1', action: 'preview', batchSize: 60, status: 'completed',
    total: rows.length, processed: rows.length, failed: 0, succeeded: rows.length, version: 1, message: '核对完成',
    updatedAt: '2026-12-26T08:15:00Z', projectIds: rows.map(r => r.projectId), rows, ...extra } }
}
function create(company = ref('company'), all = false) {
  return mount(HistoricalBomSync, { props: { token: 'test', projectId: all ? undefined : 'id1' }, global: {
    plugins: [ElementPlus], provide: { historicalBomCompany: company },
    stubs: {
      ElDrawer: { props: ['modelValue'], template: '<div v-if="modelValue"><slot /></div>' },
      ElDialog: { props: ['modelValue'], template: '<div v-if="modelValue"><slot /><slot name="footer"/></div>' },
    },
  } })
}
async function click(wrapper: ReturnType<typeof create>, text: string) {
  const button = wrapper.findAll('button').find(b => b.text() === text)
  expect(button, text).toBeDefined()
  await button!.trigger('click')
  await flushPromises()
}
const accepted = 'confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>

it('无授权公司隐藏入口', () => {
  const wrapper = create(ref(''))
  expect(wrapper.find('button').exists()).toBe(false)
  wrapper.unmount()
})

it('公司范围跨页选择，只有完整唯一匹配默认勾选，取消确认不写入', async () => {
  const rows = Array.from({ length: 64 }, (_, i) => row(i + 1))
  rows[1] = row(2, 'partial')
  rows[2] = row(3, 'conflict')
  rows[3] = row(4, 'same')
  api.historyBomTargets.mockResolvedValue({ batchSize: 60, projects: rows })
  api.startHistoryBomJob.mockResolvedValueOnce(job(rows, { projectId: null }))
    .mockResolvedValueOnce(job([row(1, 'done')], { projectId: null, action: 'confirm', id: 'saved' }))
  const wrapper = create(undefined, true)
  try {
    await click(wrapper, '历史 BOM 批量同步')
    expect(api.historyBomTargets).toHaveBeenCalledWith('company', undefined, 'test', expect.anything())
    expect(api.startHistoryBomJob).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain('筛选 64 个项目')
    await click(wrapper, '核对筛选范围')
    expect(api.startHistoryBomJob).toHaveBeenCalledWith({ companyId: 'company', projectId: undefined }, 'preview', 60,
      rows.map(r => ({ projectId: r.projectId })), 'test', expect.anything())
    expect(wrapper.text()).toContain('已选 61 个项目')
    expect(wrapper.findAll('tbody tr')).toHaveLength(50)
    expect(wrapper.get('[aria-label="选择 P701793"]').attributes('disabled')).toBeDefined()
    expect(wrapper.get('[aria-label="选择 P701794"]').attributes('disabled')).toBeDefined()
    await wrapper.get('thead input').setValue(false)
    expect(wrapper.text()).toContain('已选 0 个项目')
    await wrapper.get('thead input').setValue(true)
    await wrapper.get('[aria-label="选择 P701792"]').setValue(true)
    expect(wrapper.text()).toContain('已选 62 个项目')
    vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValueOnce(accepted)
    await click(wrapper, '同步所选')
    expect(api.startHistoryBomJob).toHaveBeenCalledTimes(1)
    await click(wrapper, '同步所选')
    const sent = api.startHistoryBomJob.mock.calls[1]!
    expect(sent[1]).toBe('confirm')
    expect(sent[3]).toHaveLength(62)
    expect(sent[3]).toContainEqual(expect.objectContaining({ projectId: 'id2', stamp: 'stamp2' }))
    expect(sent[3]).toContainEqual(expect.objectContaining({ projectId: 'id64', stamp: 'stamp64' }))
    expect(wrapper.emitted('updated')).toHaveLength(1)
  } finally { wrapper.unmount() }
})
it('支持批量粘贴精确项目号，过滤未授权或不存在的项目，仅核对筛选结果', async () => {
  api.historyBomTargets.mockResolvedValue({ batchSize: 60, projects: [project(1), project(2), project(3)] })
  api.startHistoryBomJob.mockResolvedValue(job([row(1), row(3)]))
  const wrapper = create()
  try {
    await click(wrapper, '同步历史料号')
    await wrapper.get('input[placeholder="项目号 / 名称 / 料号"]').trigger('paste', { clipboardData: { getData: () => 'p70179 P70179' } })
    expect(wrapper.text()).toContain('筛选 0 个项目')
    await click(wrapper, '粘贴项目号')
    await wrapper.get('[aria-label="批量项目号"]').setValue('P70179\nP70179')
    await click(wrapper, '应用筛选')
    expect(wrapper.text()).toContain('筛选 0 个项目')
    await click(wrapper, '粘贴项目号')
    await wrapper.get('[aria-label="批量项目号"]').setValue('p701791\nP701793，P701793;P999')
    await click(wrapper, '应用筛选')
    expect(wrapper.text()).toContain('未找到 1 个项目号')
    await click(wrapper, '核对筛选范围')
    expect(api.startHistoryBomJob.mock.calls[0]![3]).toEqual([{ projectId: 'id1' }, { projectId: 'id3' }])
    expect(wrapper.text()).toContain('已选 2 个项目')
  } finally { wrapper.unmount() }
})
it('刷新服务端快照后不沿用部分匹配项目的人工勾选', async () => {
  api.readHistoryBomJob.mockResolvedValue(job([row(1, 'partial')]))
  const wrapper = create()
  try {
    await click(wrapper, '同步历史料号')
    await wrapper.get('[aria-label="选择 P701791"]').setValue(true)
    expect(wrapper.text()).toContain('已选 1 个项目')
    await click(wrapper, '刷新任务')
    expect(wrapper.text()).toContain('已选 0 个项目')
  } finally { wrapper.unmount() }
})
it('同项目多个候选须人工选择并重新核对，之后仅提交勾选项和新的核对标识', async () => {
  const conflict = { ...row(1, 'conflict'), candidates: { Master: ['03020004716', '03020001234'] } }
  api.readHistoryBomJob.mockResolvedValue(job([conflict]))
  api.previewHistoryBomChoice.mockResolvedValue([{ ...row(1), stamp: 'new-stamp' }])
  api.startHistoryBomJob.mockResolvedValue(job([row(1, 'done')], { id: 'saved', action: 'confirm' }))
  vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue(accepted)
  const wrapper = create()
  try {
    await click(wrapper, '同步历史料号')
    await wrapper.get('[aria-label="复核 P701791"]').trigger('click')
    await flushPromises()
    expect(api.checkHistoryBomProtection).not.toHaveBeenCalled()
    wrapper.findAllComponents(ElSelect).at(-1)!.vm.$emit('update:modelValue', '03020004716')
    await flushPromises()
    await click(wrapper, '核对候选')
    expect(api.previewHistoryBomChoice).toHaveBeenCalledWith('company', { projectId: 'id1', choices: { Master: '03020004716' } }, 'test', expect.anything())
    expect(api.startHistoryBomJob).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain('已选 0 个项目')
    wrapper.findComponent({ name: 'HistoricalBomReview' }).vm.$emit('closed')
    await flushPromises()
    await wrapper.get('[aria-label="选择 P701791"]').setValue(true)
    await click(wrapper, '同步所选')
    expect(api.startHistoryBomJob.mock.calls[0]![3]).toEqual([{ projectId: 'id1', stamp: 'new-stamp', choices: { Master: '03020004716' } }])
  } finally { wrapper.unmount() }
})
it('只允许缺号且有标识的类型明示放行，保留已关联项和冲突项', async () => {
  api.readHistoryBomJob.mockResolvedValue(job([row(1, 'missing')]))
  api.checkHistoryBomProtection.mockResolvedValueOnce([
    { kind: 'Master', state: 'missing', stamp: 'proof' }, { kind: 'Standard', state: 'linked' },
    { kind: 'NonStandard', state: 'conflict' }, { kind: 'Electrical', state: 'missing' },
  ]).mockResolvedValueOnce([{ kind: 'Master', state: 'confirmed' }])
  vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValueOnce(accepted)
  const wrapper = create()
  try {
    await click(wrapper, '同步历史料号')
    await wrapper.get('[aria-label="复核 P701791"]').trigger('click')
    await flushPromises()
    expect(wrapper.findAll('button').filter(b => b.text() === '确认无旧料号')).toHaveLength(1)
    await click(wrapper, '确认无旧料号')
    expect(api.checkHistoryBomProtection).toHaveBeenCalledTimes(1)
    await click(wrapper, '确认无旧料号')
    expect(api.checkHistoryBomProtection).toHaveBeenLastCalledWith('company', 'id1', 'test', expect.anything(), { kind: 'Master', stamp: 'proof' })
    expect(wrapper.text()).toContain('已确认无旧料号')
    expect(api.startHistoryBomJob).not.toHaveBeenCalled()
  } finally { wrapper.unmount() }
})
it('按类型单独关联，取消不写入，确认只发本项目的非标件及原始料号', async () => {
  const projectCode = 'P702245'
  const selection = { ...row(1, 'ready'), projectCode, hasChildren: false }
  api.historyBomTargets.mockResolvedValue({ batchSize: 60, projects: [selection] })
  api.readHistoryBomJob.mockResolvedValue(job([selection]))
  const view = Object.entries({ Master: '03020006658', Standard: '02010010366', NonStandard: '02010010370', Electrical: '02010010361' })
    .map(([kind, sourceCode]) => kind === 'NonStandard'
      ? { kind, sourceCode, currentCode: null, state: 'existing', stamp: 'single' }
      : { kind, sourceCode, currentCode: sourceCode, state: 'linked', stamp: null })
  api.checkHistoryBomProtection.mockResolvedValueOnce(view)
    .mockResolvedValueOnce(view.map(r => ({ ...r, currentCode: r.sourceCode, state: 'linked', stamp: null })))
  const confirmation = vi.spyOn(ElMessageBox, 'confirm').mockRejectedValueOnce('cancel').mockResolvedValueOnce(accepted)
  const wrapper = create()
  try {
    await click(wrapper, '同步历史料号')
    await wrapper.get('[aria-label="复核 P702245"]').trigger('click')
    await flushPromises()
    expect(wrapper.findAll('button').filter(b => b.text() === '关联已有料号')).toHaveLength(1)
    await click(wrapper, '关联已有料号')
    expect(api.checkHistoryBomProtection).toHaveBeenCalledTimes(1)
    expect(confirmation.mock.calls[0][0]).toMatch(/P702245.*非标件.*02010010370.*不修改 U9C/)
    await click(wrapper, '关联已有料号')
    expect(api.checkHistoryBomProtection).toHaveBeenLastCalledWith('company', 'id1', 'test', expect.anything(),
      { kind: 'NonStandard', stamp: 'single', linkCode: '02010010370' })
    expect(wrapper.text()).toContain('非标件已关联 02010010370')
    expect(wrapper.find('[aria-label="非标件关联已有料号"]').exists()).toBe(false)
    expect(api.startHistoryBomJob).not.toHaveBeenCalled()
  } finally { wrapper.unmount() }
})
it('关闭不停止后台，重开恢复进度，增量核对、暂停继续、失败重试均保留已完成项', async () => {
  vi.useFakeTimers()
  const ids = ['id1', 'id2']
  const initial = job([row(1)], { status: 'running', projectIds: ids, total: 2 })
  api.historyBomTargets.mockResolvedValue({ batchSize: 60, projects: [project(1), project(2)] })
  api.readHistoryBomJob.mockResolvedValueOnce(initial).mockResolvedValueOnce(initial)
    .mockResolvedValueOnce(job([row(2, 'failed')], { status: 'failed', total: 2, processed: 2, projectIds: null, failed: 1, incremental: true, version: 2 }))
  api.controlHistoryBomJob.mockResolvedValueOnce(job([row(1)], { status: 'paused', projectIds: ids, total: 2 }))
    .mockResolvedValueOnce(initial).mockResolvedValueOnce(job([row(1), row(2)]))
  vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue(accepted)
  const wrapper = create()
  try {
    await click(wrapper, '同步历史料号')
    await click(wrapper, '关闭')
    await vi.advanceTimersByTimeAsync(4500)
    expect(api.readHistoryBomJob).toHaveBeenCalledTimes(1)
    await click(wrapper, '同步历史料号')
    await click(wrapper, '暂停')
    expect(wrapper.text()).toContain('已暂停')
    await click(wrapper, '继续')
    await vi.advanceTimersByTimeAsync(2200)
    await flushPromises()
    expect(api.readHistoryBomJob).toHaveBeenLastCalledWith({ companyId: 'company', projectId: 'id1' }, 'test', expect.anything(), 'job', 1)
    expect(wrapper.text()).toContain('已选 1 个项目')
    expect(wrapper.text()).toContain('失败 1')
    await click(wrapper, '重试失败项')
    expect(api.controlHistoryBomJob.mock.calls.map(c => c[2])).toEqual(['pause', 'resume', 'retry'])
    expect(wrapper.text()).toContain('已选 2 个项目')
    expect(api.startHistoryBomJob).not.toHaveBeenCalled()
  } finally { wrapper.unmount() }
})
it('切换账号公司丢弃旧任务的迟到结果', async () => {
  const company = ref('company')
  const wrapper = create(company)
  let resolve!: (value: ReturnType<typeof job>) => void
  api.readHistoryBomJob.mockImplementation(() => new Promise(callback => { resolve = callback }))
  try {
    await click(wrapper, '同步历史料号')
    company.value = 'other'
    await flushPromises()
    resolve(job([row(1)]))
    await flushPromises()
    expect(wrapper.text()).not.toContain('03020004716')
    expect(api.startHistoryBomJob).not.toHaveBeenCalled()
  } finally { wrapper.unmount() }
})
it('按事业部、建项日、订单日、主子项目、状态过滤，缺日期的记录不匹配范围', () => {
  const projects: HistoryEntry[] = [1, 2, 3].map(n => ({ ...project(n), state: 'partial' }))
  const filters = { ...defaultFilters(), division: 'T1', level: 'child' as const, state: 'partial' as const }
  expect(filterHistory(projects, filters, new Set())).toEqual([projects[2]])
  expect(filterHistory(projects, { ...defaultFilters(), dates: ['2026-12-26', '2026-12-26'] }, new Set())).toHaveLength(3)
  expect(filterHistory(projects, { ...defaultFilters(), dateField: 'orderDate', dates: ['2024-01-01', '2024-01-01'] }, new Set())).toHaveLength(2)
})
it('导出异常沿用 Excel 模板，保留料号前导零、原值与业务日期，不将文本识别成公式', async () => {
  const entry: HistoryEntry = { ...project(1), name: '=A1+2', state: 'conflict', result: row(1, 'conflict') }
  const { blob, filename } = historyWorkbook([entry], '公司', '张三', 'P/701791', true, '2026-12-25T19:00:00Z')
  expect(filename).toBe('P_701791_历史BOM料号异常清单_2026-12-26.xlsx')
  const buffer = await new Promise<ArrayBuffer>(resolve => {
    const reader = new FileReader()
    reader.onload = () => resolve(reader.result as ArrayBuffer)
    reader.readAsArrayBuffer(blob)
  })
  const files = unzipSync(new Uint8Array(buffer))
  const sheet = strFromU8(files['xl/worksheets/sheet1.xml']!)
  expect(files['xl/media/uplm-company-logo.png']).toBeDefined()
  expect(sheet).toContain('03020004716')
  expect(sheet).toContain('=A1+2')
  expect(sheet).not.toContain('<f>')
  expect(sheet).toContain('存在冲突')
})
