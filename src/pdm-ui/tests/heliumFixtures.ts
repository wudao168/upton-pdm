import type { HeliumStudy } from '../src/designTools/helium'

// 旧方案的计算基准独立于录入页的当前预设。
export const previousSingleBox = {
  length:'500',width:'400',height:'300',occupied:'20',chamberVolume:'60',
  partPump:'手动时长',partTime:'3',partSpeed:'17.01',stabilizeTime:'1',recoverTime:'3',
} satisfies Partial<HeliumStudy>
