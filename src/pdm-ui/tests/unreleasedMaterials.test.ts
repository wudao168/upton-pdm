import { describe, expect, it, vi } from 'vitest'
import { checkMaterials, omissions, type MaterialPendingLine } from '../src/unreleasedMaterials'
import { useNotificationPopups } from '../src/notificationReminders'
import type { UserNotification } from '../src/types'
import { ElMessageBox } from 'element-plus'
import { requestJson } from '../src/api'
vi.mock('../src/api', () => ({ requestJson: vi.fn() }))
const first = { key:'std',kind: 'Standard', name: '待发布', itemIds:['a','b'], days:7 } as MaterialPendingLine
const second = { key:'el',kind:'Electrical', name:'电气件', itemIds:['e'] } as MaterialPendingLine
describe('未发布物料',()=>{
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
