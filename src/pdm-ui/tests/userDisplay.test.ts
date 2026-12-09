import { describe, expect, it } from 'vitest'
import { ref } from 'vue'
import { resolveUserDisplayName, useDirectoryDisplayName } from '../src/userDisplay'
import type { PdmUser } from '../src/types'

const users = [
  { username: 'liupengbo', displayName: '刘鹏搏' },
] as any

describe('resolveUserDisplayName', () => {
  it('目录更新、同名、大小写与合并目录的优先级沿用当前会话', () => {
    const directory = ref([{ username: 'Éva', displayName: '张工' },
      { username: 'e\u0301va', displayName: '后备姓名' }, { username: 'chen', displayName: '张工' }] as PdmUser[])
    const name = useDirectoryDisplayName(() => directory.value)
    expect(name(' ÉVA ')).toBe('张工')
    expect(name('chen')).toBe('张工')
    directory.value[0]!.displayName = '李工'
    expect(name('éva')).toBe('李工')
    directory.value = directory.value.slice(1)
    expect(name('Éva')).toBe('后备姓名')
    directory.value = []
    expect(name('chen')).toBe('姓名待补充')
  })
  it('业务界面优先显示姓名，未知账号提示姓名待补充', () => {
    expect(resolveUserDisplayName(users, 'LIUPENGBO')).toBe('刘鹏搏')
    expect(resolveUserDisplayName(users, 'unknown-user')).toBe('姓名待补充')
    expect(resolveUserDisplayName(users, '', '待分配')).toBe('待分配')
  })
})
