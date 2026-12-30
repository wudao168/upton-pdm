import { expect, it } from 'vitest'
import { canViewNavigation, canViewProductionTab, isProductionStatusTab } from '../src/navigationAccess'
import { supplyPlan, openIssues } from '../src/productionSupply'

it('按自然日分配加工节点，过期批次不生成倒排日期', () => {
  expect(supplyPlan(['备料','加工','发货'], '2026-12-30','2027-01-03').map(n => n.planned))
    .toEqual(['2026-12-30','2027-01-01','2027-01-03'])
  expect(supplyPlan(['发货'], '2026-12-30','2026-12-28')[0]?.planned).toBe('2026-12-30')
})
it('只关闭关联的异常', () => {
  const base = { requestId:'a', actor:'u', at:'2026-12-30', kind:'Issue', text:'异常' }
  const other = { ...base, requestId:'b' }
  expect(openIssues({ category:'', nodes:[], entries:[base, other, { ...base, requestId:'c', kind:'Resolve', issueId:'a' }] })).toEqual([other])
})
it('仅有生产状态或分配权限不显示跟单看板', () => {
  expect(canViewProductionTab('supply', key => ['production.status.view','production.assign'].includes(key))).toBe(false)
  expect(canViewProductionTab('supply', key => key === 'production.supply.view')).toBe(true)
  expect(canViewNavigation('production-external', key => key === 'production.supply.view')).toBe(true)
  expect(isProductionStatusTab('supply')).toBe(false)
})
