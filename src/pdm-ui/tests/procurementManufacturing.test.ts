import {describe,it,expect} from 'vitest'
import { productionMovementNote } from '../src/productionTracking'
import {summarizeProcurementTracking,deliveryDay} from '../src/procurementMetrics'
import {isManufacturing,manufacturingValue,manufacturingStats} from '../src/procurementManufacturing'
import type {ProjectProcurementTrackingItem} from '../src/types'

it('分配路线显示中文，人工备注不替换', () => {
  expect(productionMovementNote('External', 'Assigned')).toBe('外协分配')
  expect(productionMovementNote('Self', 'Assigned')).toBe('自制分配')
  expect(productionMovementNote('External', 'Pass')).toBe('External')
})

it('系统改派备注只解析负责人，备料和手工备注保留原始说明', () => {
  const note = '外协 10 → 外协 8；供应商：甲 → 乙；负责人：testA → testB；承诺日期：未设置 → 2027-01-01；原因：testA 留言'
  const person = (value: string) => value === 'testA' ? '李一' : '张二'
  const expected = note.replace('testA → testB', '李一 → 张二')
  expect(productionMovementNote(note, 'AllocationChanged', person)).toBe(expected)
  expect(productionMovementNote(note, 'Pass', person)).toBe(note)
  const item = row(), tracking = item.manufacturing!
  const event = { note, kind: 'AllocationChanged', occurredAt: '2027-01-01' }
  tracking.latestNote = note
  tracking.batches[0]!.history = [event as import('../src/productionTracking').ProductionMovement]
  expect(manufacturingValue(item, 'purchaseRemark', person)).toBe(expected)
  tracking.latestNote = event.note = 'External'
  event.kind = 'Rework'
  expect(manufacturingValue(item, 'purchaseRemark', person)).toBe('External')
})

function row():ProjectProcurementTrackingItem {
  return {sequence:1,projectCode:'P1',materialCode:'0204',materialName:'支架',quantity:10,bomKind:'非标件',purchaseRequisitionNumbers:[],purchaseRequisitionStatus:'',purchaseOrderNumbers:[],purchaseOrderStatus:'',purchaseQuantity:999,arrivedQuantity:999,requestedQuantity:null,approvedQuantity:null,details:[],impactStage:'Assembly',assemblyStartDate:'2026-10-25',manufacturing:{releasePackageId:'release',lineId:'line',revision:'A',publishedAt:'2026-10-20',receivedAt:'2026-10-21',status:'分批流转',assignedQuantity:10,submittedQuantity:8,qualifiedQuantity:5,issuedQuantity:2,requiredOn:'2026-10-24',forecastOn:'2026-10-26',batches:[{id:'batch',route:'External',quantity:10,status:'质检',promisedOn:'2026-10-26',deliveredQuantity:10,submittedQuantity:8,qualifiedQuantity:5,issuedQuantity:2,history:[]}]}}
}
describe('非标件制造跟踪口径',()=>{
  it('返工的原交期和新承诺不重复计入交期异常，尚有首交时同时核对两种交期',()=>{
    const r=row(), m=r.manufacturing!, batch=m.batches[0]
    batch.promisedOn='2026-10-20'
    batch.external={pendingDelivery:0,pendingReceipt:0,pendingInspection:0,pendingResubmit:5,
      pendingReentry:0,pendingReinspection:0,scrapped:0,node:'已完成',nodeLate:false,reworkPromise:'2026-10-26',rounds:[]}
    const stats=()=>summarizeProcurementTracking([r],deliveryDay('2026-10-23'))
    expect(stats()).toMatchObject({overdue:0,mismatch:1,exceptions:1,assembly:1})
    batch.external.pendingDelivery=2
    expect(stats()).toMatchObject({overdue:1,mismatch:1,exceptions:1})
    batch.external.pendingDelivery=0
    batch.external.reworkPromise=null
    m.forecastOn=null
    expect(stats()).toMatchObject({overdue:0,mismatch:0,unconfirmed:1})
    m.qualifiedQuantity=10
    m.status='变更待处理'
    expect(stats().complete).toBe(0)
    m.status='齐套待领用／含让步接收'
    expect(stats()).toMatchObject({complete:1,exceptions:0,unconfirmed:0})
  })
  it('转线下保留实际领用和已检数量，未检部分不算齐套',()=>{
    const item = row()
    item.manufacturing!.flowStatus = 'Offline'
    item.manufacturing!.forecastOn = null
    expect(manufacturingValue(item, 'purchaseOrderStatus')).toBe('线下执行')
    expect(manufacturingValue(item, 'purchaseRequisitionStatus')).toBe('线下执行')
    expect(manufacturingValue(item, 'receiptQuantity')).toBe(5)
    expect(manufacturingValue(item, 'issueQuantity')).toBe(2)
    expect(manufacturingStats([item], '2026-10-28')).toMatchObject({total:1, complete:0, overdue:0, mismatch:0})
  })
  it('同一非标分类按业务来源区分计划外采购与制造，兼容旧版数据和出入库续行',()=>{
    const purchase={...row(),manufacturing:undefined,isPurchase:true}
    expect(isManufacturing(purchase)).toBe(false)
    expect(isManufacturing({...purchase,bomKind:'标准件；非标件',isWarehouseMovementRow:true})).toBe(false)
    expect(manufacturingValue(purchase,'dataSource')).toBe('U9C')
    expect(isManufacturing({...purchase,isPurchase:undefined})).toBe(true)
    expect(isManufacturing({...row(),isPurchase:true})).toBe(true)
    expect(manufacturingStats([purchase,row()],'2026-10-22').total).toBe(1)
  })
  it('交检、合格、领用分别取制造记录，不采用采购数或到货数',()=>{
    const r=row();expect(manufacturingValue(r,'purchaseQuantity')).toBe(10);expect(manufacturingValue(r,'arrivedQuantity')).toBe(8)
    expect(manufacturingValue(r,'receiptQuantity')).toBe(5);expect(manufacturingValue(r,'issueQuantity')).toBe(2);expect(manufacturingValue(r,'inventoryQuantity')).toBe(3)
    expect(manufacturingValue(r,'purchaseRequisitionNumbers')).toEqual([])
    const stats=manufacturingStats([r],'2026-10-27');expect(stats).toMatchObject({total:1,complete:0,overdue:1,mismatch:1,shortage:1,unassigned:0})
    r.manufacturing!.submittedQuantity=10;expect(manufacturingStats([r],'2026-10-27').complete).toBe(0)
    r.manufacturing!.qualifiedQuantity=10;expect(manufacturingStats([r],'2026-10-27')).toMatchObject({complete:1,overdue:0,mismatch:0,shortage:0})
  })
  it('未完全分配且整行交期待确认时，仍检查已有未完成批次的过期承诺',()=>{
    const r=row();r.manufacturing!.assignedQuantity=6;r.manufacturing!.forecastOn=null;r.manufacturing!.batches[0]!.promisedOn='2026-10-20'
    expect(manufacturingStats([r],'2026-10-22')).toMatchObject({overdue:1,unassigned:1})
    r.manufacturing!.qualifiedQuantity=1;r.manufacturing!.issuedQuantity=2;expect(manufacturingValue(r,'inventoryQuantity')).toBe(0)
  })
  it('制造齐套统计排除标准件、仓库明细和零需求记录',()=>{
    const r=row(),standard={...r,bomKind:'标准件',manufacturing:undefined},cancelled={...r,quantity:0}
    expect(manufacturingStats([r,standard,cancelled],'2026-10-22').total).toBe(1)
    expect(manufacturingValue(standard,'arrivedQuantity')).toBe(999)
  })
})
