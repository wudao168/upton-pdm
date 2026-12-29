import { describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { checkMaterials, omissions, pendingQuantityText, type MaterialPendingLine, type ProjectMaterials } from '../src/unreleasedMaterials'
import UnreleasedMaterials from '../src/components/UnreleasedMaterials.vue'
import { useNotificationPopups } from '../src/notificationReminders'
import type { UserNotification } from '../src/types'
import { ElMessageBox } from 'element-plus'
import { requestJson } from '../src/api'
vi.mock('../src/api', () => ({ requestJson: vi.fn() }))
const first = { key:'std',kind: 'Standard', name: '待发布', itemIds:['a','b'], days:7 } as MaterialPendingLine
const second = { key:'el',kind:'Electrical', name:'电气件', itemIds:['e'] } as MaterialPendingLine
const summary = { kind: 'NonStandard', targetQuantity: 62, publishedQuantity: 58, inReviewQuantity: 2, quantity: 2 } as const
const balance: MaterialPendingLine = {
  key:'N3', kind:'NonStandard', name:'底板', code:'N-3', itemIds:['n3'], targetQuantity:1, publishedQuantity:0,
  inReviewQuantity:0, quantity:1, remaining:1, locked:false, reason:'新增未发布', since:'2026-12-29', days:8, level:1,
  status:'待处理', engineers:['工程师甲'], engineerIds:['u1'], canDefer:true, historical:false,
}
const details: ProjectMaterials = {
  projectId:'p', projectCode:'P1', department:'测试部', version:1, totals:[summary],
  rows:[balance, { ...balance, key:'N4', code:'N-4', name:'定位块', itemIds:['n4'], days:2 }],
}
const global = { stubs: { ElDialog: true, ElDatePicker: true } }
describe('未发布物料',()=>{
  it('项目完整合计包括足量及审批物料，筛选只改变当前清单合计',async()=>{
    const wrapper = mount(UnreleasedMaterials, { props:{ project:details }, global })
    const total = () => wrapper.get('[aria-label="非标件合计"]').text()
    const expected = /需求数量 62\s*已发布数量 58\s*审批中数量 2\s*待发布数量 2/
    expect(total()).toMatch(expected)
    expect(wrapper.findAll('tbody tr')).toHaveLength(2)
    expect(wrapper.findAll('th').map(h=>h.text())).toEqual(expect.arrayContaining(['需求数量','已发布数量','审批中数量','待发布数量']))
    expect(wrapper.get('tbody tr').findAll('.watch-quantity').map(c=>c.text())).toEqual(['1','0','0','1'])
    await wrapper.get('[aria-label="搜索未发布物料"]').setValue('底板')
    expect(wrapper.findAll('tbody tr')).toHaveLength(1)
    expect(wrapper.get('[aria-label="当前清单合计"]').text()).toContain('待发布数量 1')
    expect(total()).toMatch(expected)
    await wrapper.setProps({ project: { ...details, rows:[], totals:[{...summary, inReviewQuantity:4, quantity:0}] } })
    expect(total()).toContain('待发布数量 0')
    expect(wrapper.text()).toContain('当前范围内没有待发布物料')
    wrapper.unmount()
  })
  it('报表展示四项数量，审批锁定的余额不再提示遗漏或允许操作', async()=>{
    const locked = {...balance, targetQuantity:6, publishedQuantity:2, inReviewQuantity:2, quantity:2, remaining:2, locked:true,
      status:'审批中，待审批结束后处理', canDefer:false}
    const view = {...details, rows:[locked]}
    vi.mocked(requestJson).mockResolvedValue([view])
    const wrapper = mount(UnreleasedMaterials, { props:{ report:true, active:true, token:'token' }, global })
    await flushPromises()
    expect(wrapper.get('[aria-label="当前清单合计"]').text()).toContain('审批中数量 2')
    expect(wrapper.get('tbody tr').findAll('.watch-quantity').map(c=>c.text())).toEqual(['6','2','2','2'])
    expect(wrapper.get('tbody button').attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain(locked.status)
    expect(omissions([locked],{ scope:'NonStandardSupplement', selectedBomItemIds:['n4'] })).toEqual([])
    vi.mocked(requestJson).mockResolvedValue(view)
    expect(await checkMaterials('p','token')).toBe(true)
    expect(pendingQuantityText(locked)).toBe('需求数量 6 · 已发布数量 2 · 审批中数量 2 · 待发布数量 2')
    expect(pendingQuantityText({...first, remaining:3})).toBe('待发布数量 3')
    wrapper.unmount()
  })
  it('只提示目标专业中没有完整纳入的物料',()=>{
    const pkg={ scope:'StandardSupplement', selectedBomItemIds:['a'] } as const
    expect(omissions([first,second],pkg)).toEqual([first])
    expect(omissions([first,second],{...pkg,selectedBomItemIds:['a','b']})).toEqual([])
    expect(omissions([first,second],{...pkg,scope:'ElectricalDrawing'})).toEqual([])
    expect(omissions([first,second],{...pkg,scope:'ElectricalLongLead'})).toEqual([second])
  })
  it('终验收可返回核对或继续，空清单无需确认',async()=>{
    vi.mocked(requestJson).mockResolvedValue({projectId:'p',rows:[first]})
    const confirm=vi.spyOn(ElMessageBox,'confirm').mockRejectedValueOnce('cancel')
    vi.mocked(confirm, { partial: true }).mockResolvedValueOnce('confirm')
    expect(await checkMaterials('p','token')).toBe(false)
    expect(await checkMaterials('p','token')).toBe(true)
    vi.mocked(requestJson).mockResolvedValue({projectId:'p',rows:[]})
    expect(await checkMaterials('p','token')).toBe(true)
    expect(confirm).toHaveBeenCalledTimes(2)
    confirm.mockRestore()
  })
  it('离线后首次登录也提醒，同日不重复，次日可再次显示',()=>{
    const item = {id:'today',category:'BomUnreleased',recipient:'user',projectId:'p',workKind:'exception'} as UserNotification
    const receive=(id:string)=>{const p=useNotificationPopups();p.receive({notifications:[{...item,id}],popupNotificationIds:[id]});return p.messages.value.length}
    expect(receive('day1')).toBe(1)
    expect(receive('day1')).toBe(0)
    expect(receive('day2')).toBe(1)
  })
})
