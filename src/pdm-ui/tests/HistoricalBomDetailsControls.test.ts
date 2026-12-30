import { computed, defineComponent, h, ref, watch } from 'vue'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils'
import ElementPlus, { ElMessage, ElMessageBox, ElSelect } from 'element-plus'
import HistoricalBomDetails from '../src/components/HistoricalBomDetails.vue'

const request = vi.hoisted(() => vi.fn())
vi.mock('../src/api', () => ({ requestJson: request }))

// Replace only the drawer's teleport and transition. Use real ElSelect/ElOption/ElCheckbox.
const drawer = defineComponent({
  props: { modelValue: Boolean },
  emits: ['close'],
  setup(props, { slots, emit }) {
    watch(() => props.modelValue, value => { if (!value) emit('close') })
    return () => props.modelValue ? h('aside', [slots.default?.(), slots.footer?.()]) : null
  },
})
const company = ref('C1')
const path = '/api/bom-history/details/'
const targets = [{ projectId: 'P1', code: 'A001', name: '主轴' }, { projectId: 'P2', code: 'A002', name: '夹具' }]
const newRow = { action: '新增', code: 'A', name: '气缸', total: 3, unit: '个', sequences: '10', message: '' }
function preview(projectId: string) {
  return [
    { kind: 1, lastBatchId: 'B1', stamp: projectId + '-EL', localCount: 1, sourceCount: 4, rows: [
      { ...newRow, historicalRestrictionLabel: '已归档、虚拟件' },
      { ...newRow, action: '变化', code: 'B', local: 2 },
      { ...newRow, action: '异常', code: 'C' },
      { ...newRow, action: '保留', code: 'D' },
    ] },
    { kind: 2, localCount: 0, sourceCount: 1, rows: [{ ...newRow, code: 'E' }], issue: '缺少版本依据' },
    { kind: 3, stamp: projectId + '-NS', localCount: 0, sourceCount: 1, rows: [{ ...newRow, code: 'F' }] },
  ]
}
const task = (status: string) => ({ id: 'J1', status, processed: 1, total: 2, failed: status === 'failed' ? 1 : 0, message: status,
  rows: [{ projectCode: 'A001', state: status, message: '测试项目结果' }] })
let jobStatus: string | undefined
const calls = (suffix: string) => request.mock.calls.filter(call => call[0] === path + suffix)
const bodies = (suffix: string) => calls(suffix).map(call => JSON.parse(call[1].body))
const setup = (projectId?: string, disabled = false) => mount(HistoricalBomDetails, {
  attachTo: document.body, props: { projectId, token: 'fixture', disabled },
  global: { plugins: [ElementPlus], provide: { historicalDetailCompany: computed(() => company.value) }, stubs: { ElDrawer: drawer } },
})
type View = ReturnType<typeof setup>
function button(w: View, label: string) {
  const found = w.findAll('button').find(b => b.text().trim() === label)
  expect(found, label).toBeDefined()
  return found!
}
async function click(w: View, label: string) {
  await button(w, label).trigger('click')
  await flushPromises()
}
const checked = (w: View, code: string) => (w.get('input[aria-label="选择 ' + code + '"]').element as HTMLInputElement).checked
const accepted = 'confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>
enableAutoUnmount(afterEach)
beforeEach(() => {
  company.value = 'C1'
  jobStatus = undefined
  vi.spyOn(ElMessageBox, 'confirm').mockResolvedValue(accepted)
  request.mockReset().mockImplementation(async (url: string, init: RequestInit) => {
    const body = JSON.parse(String(init.body))
    switch (url.slice(path.length)) {
      case 'targets': return targets
      case 'preview': return preview(body.projectId)
      case 'undo': case 'confirm': return {}
      case 'jobs': jobStatus = 'running'; return task(jobStatus)
      case 'progress':
        if (body.command === 'pause') jobStatus = 'paused'
        if (body.command === 'resume' || body.command === 'retry') jobStatus = 'running'
        return { job: jobStatus ? task(jobStatus) : null }
      default: throw new Error('请求路径与预期不符')
    }
  })
})
afterEach(() => { ElMessage.closeAll(); vi.restoreAllMocks() })

it('615、618、622、624、625、626 单项目按基线和行状态选中，取消后重新确认、保留受限提醒', async () => {
  const w = setup('P1', true)
  await flushPromises()
  const trigger = w.get('.history-detail-trigger')
  expect(trigger.attributes('disabled')).toBeDefined()
  expect(trigger.attributes('title')).toContain('请先保存')
  await trigger.trigger('click')
  expect(calls('preview')).toHaveLength(0)
  await w.setProps({ disabled: false })
  await click(w, '从 U9 同步明细')
  expect(bodies('targets')).toEqual([{ companyId: 'C1', projectId: 'P1' }])
  expect(bodies('preview')).toEqual([{ companyId: 'C1', projectId: 'P1' }])
  expect(w.findAll('section')).toHaveLength(3)
  expect(w.text()).toContain('已归档、虚拟件')
  expect(w.text()).toContain('缺少版本依据')
  expect(checked(w, 'A')).toBe(true)
  expect(checked(w, 'B')).toBe(false)
  expect(checked(w, 'F')).toBe(true)
  for (const code of ['C', 'D', 'E']) {
    const field = w.get('input[aria-label="选择 ' + code + '"]')
    expect(field.attributes('disabled')).toBeDefined()
    expect(checked(w, code)).toBe(false)
  }
  await w.get('input[aria-label="选择 B"]').setValue(true)
  expect(w.text()).toContain('已选 3 行')
  const category = w.findAll('section')[0]!.get('.el-checkbox input')
  await category.setValue(false)
  expect(checked(w, 'A')).toBe(false)
  expect(checked(w, 'B')).toBe(false)
  await category.setValue(true)
  expect(checked(w, 'A')).toBe(true)
  expect(checked(w, 'B')).toBe(false)
  await click(w, '关闭')
  expect(w.find('aside').exists()).toBe(false)
  expect(calls('confirm')).toHaveLength(0)
  await click(w, '从 U9 同步明细')
  await click(w, '核对明细')
  await w.get('input[aria-label="选择 B"]').setValue(true)
  vi.mocked(ElMessageBox.confirm).mockRejectedValueOnce('cancel')
  await click(w, '确认同步')
  expect(calls('confirm')).toHaveLength(0)
  expect(w.find('aside').exists()).toBe(true)
  await click(w, '确认同步')
  expect(ElMessageBox.confirm).toHaveBeenCalledWith(expect.stringContaining('其中 1 行受限'), '确认同步明细', expect.anything())
  expect(bodies('confirm')).toEqual([{ projectId: 'P1', companyId: 'C1', choices: [
    { kind: 1, stamp: 'P1-EL', codes: ['A','B'] }, { kind: 3, stamp: 'P1-NS', codes: ['F'] },
  ] }])
  expect(w.emitted('updated')).toHaveLength(1)
  expect(w.find('aside').exists()).toBe(false)
})

it('623 撤销只提交目标项目、类别和最近一次同步批次，取消不提交', async () => {
  const w = setup('P1')
  await flushPromises()
  await click(w, '从 U9 同步明细')
  vi.mocked(ElMessageBox.confirm).mockRejectedValueOnce('cancel')
  await click(w, '撤销同步')
  expect(calls('undo')).toHaveLength(0)
  await click(w, '撤销同步')
  expect(bodies('undo')).toEqual([{ projectId: 'P1', companyId: 'C1', kinds: [1], batchId: 'B1' }])
  expect(w.emitted('updated')).toHaveLength(1)
})

it('616、617、618、619、620、621 批量真实选择器切换项目，提交后暂停、继续、刷新、重试失败', async () => {
  const w = setup()
  await click(w, '批量同步明细')
  expect(button(w, '核对明细').attributes('disabled')).toBeDefined()
  await w.get('.el-select__wrapper').trigger('click')
  await flushPromises()
  const choose = async (text: string) => {
    const option = Array.from(document.querySelectorAll<HTMLElement>('.el-select-dropdown__item')).find(el => el.textContent?.includes(text))
    expect(option, text).toBeDefined()
    option!.click()
    await flushPromises()
  }
  await choose('A001 · 主轴')
  await click(w, '核对明细')
  expect(w.findAll('section')).toHaveLength(3)
  await choose('A002 · 夹具')
  expect(w.findAll('section')).toHaveLength(0)
  expect(button(w, '确认同步').attributes('disabled')).toBeDefined()
  await click(w, '核对明细')
  expect(w.findAll('section')).toHaveLength(6)
  await click(w, '确认同步')
  expect(bodies('jobs')).toEqual([{ companyId: 'C1', projects: ['P1','P2'].map(projectId => ({
    projectId, companyId: 'C1', choices: [
      { kind: 1, stamp: projectId + '-EL', codes: ['A'] },
      { kind: 3, stamp: projectId + '-NS', codes: ['F'] },
    ],
  })) }])
  expect(w.getComponent(ElSelect).props('disabled')).toBe(true)
  await click(w, '暂停')
  expect(bodies('progress').at(-1)).toEqual({ id:'J1', command:'pause', companyId:'C1' })
  await click(w, '继续')
  expect(bodies('progress').at(-1)).toEqual({ id:'J1', command:'resume', companyId:'C1' })
  jobStatus = 'failed'
  await click(w, '刷新进度')
  expect(w.text()).toContain('测试项目结果')
  await click(w, '重试失败')
  expect(bodies('progress').at(-1)).toEqual({ id:'J1', command:'retry', companyId:'C1' })
  expect(w.emitted('updated')).toHaveLength(1)
})

it('公司变化和退出使已经发出的预览失效，旧预览不能写入新会话', async () => {
  const w = setup('P1')
  await flushPromises()
  let resolve!: (value: unknown) => void
  request.mockImplementationOnce(() => new Promise(done => { resolve = done }))
  await click(w, '从 U9 同步明细')
  expect(button(w, '核对明细').attributes('disabled')).toBeDefined()
  const signal = calls('preview')[0]![1].signal
  company.value = 'C2'
  await flushPromises()
  expect(signal.aborted).toBe(true)
  resolve(preview('P1'))
  await flushPromises()
  expect(w.find('aside').exists()).toBe(false)
  expect(bodies('targets').at(-1)).toEqual({ companyId:'C2', projectId:'P1' })
  await w.setProps({ token: '' })
  expect(w.find('.history-detail-trigger').exists()).toBe(false)
  expect(calls('confirm')).toHaveLength(0)
})

it('等待确认时修改受限状态不允许提交过期选择，恢复后只写一次', async () => {
  const w = setup('P1')
  await flushPromises()
  await click(w, '从 U9 同步明细')
  let finish!: () => void
  vi.mocked(ElMessageBox.confirm).mockImplementationOnce(() => new Promise(resolve => { finish = () => resolve(accepted) }))
  await click(w, '确认同步')
  expect(button(w, '确认同步').attributes('disabled')).toBeDefined()
  await w.setProps({ disabled:true })
  finish()
  await flushPromises()
  expect(calls('confirm')).toHaveLength(0)
  await w.setProps({ disabled:false })
  await click(w, '确认同步')
  expect(calls('confirm')).toHaveLength(1)
})
