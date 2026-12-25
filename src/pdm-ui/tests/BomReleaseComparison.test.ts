import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import BomReleaseComparison from '../src/components/BomReleaseComparison.vue'
import type { BomComparisonSnapshot } from '../src/bomReleaseComparison'
import type { BomItem } from '../src/types'

const item = (code: string, quantity = 1, revision = 'A'): BomItem => ({ sequence: 1, drawingNumber: code, name: code, quantity, unit: '001', revision, complete: true })
const snapshots: BomComparisonSnapshot[] = [1, 2, 3, 4].map(version => ({ id: `v${version}`, label: `S-V0${version}`, packageNumber: `RP-${version}`, versionNumber: version,
  releasedAt: `2026-10-${10 + version}T00:00:00Z`, items: [item('A', version), item('B', 1, `S-V0${version}`), ...(version === 4 ? [item('C')] : [])] }))

describe('BOM发布包多选对比', () => {
  it('按日期显示四个版本，默认过滤仅版号不同的物料，基准可切换', async () => {
    const wrapper = mount(BomReleaseComparison, { props: { snapshots: [snapshots[3]!, snapshots[1]!, snapshots[0]!, snapshots[2]!] } })
    const codeList = () => wrapper.findAll('tbody tr[data-material]').map(row => row.attributes('data-material'))
    expect(wrapper.findAll('thead th strong').map(th => th.text())).toEqual(['S-V01', 'S-V02', 'S-V03', 'S-V04'])
    expect(codeList()).toEqual(['A', 'C'])
    expect(wrapper.get('tbody tr[data-material="A"]').text()).toContain('数量 1 → 4')
    await wrapper.get('select').setValue('v4')
    expect(wrapper.findAll('thead th strong').map(th => th.text())).toEqual(['S-V04', 'S-V01', 'S-V02', 'S-V03'])
    expect(wrapper.get('tbody tr[data-material="A"]').text()).toContain('数量 4 → 1')
    expect(wrapper.get('tbody tr[data-material="C"] td[data-status="removed"]').text()).toBe('删除')
    await wrapper.get('input[type="checkbox"]').setValue(false)
    expect(codeList()).toEqual(['A', 'B', 'C'])
    expect(wrapper.get('tbody tr[data-material="B"]').findAll('[data-status="same"]')).toHaveLength(3)
    expect(wrapper.emitted('save')).toBeUndefined()
    wrapper.unmount()
  })

  it('物料一致时提示无差异，单独打开一个版本仍显示物料', async () => {
    const wrapper = mount(BomReleaseComparison, { props: { snapshots: [snapshots[0]!, { ...snapshots[1]!, items: snapshots[0]!.items }] } })
    expect(wrapper.text()).toContain('无物料差异')
    await wrapper.setProps({ snapshots: [snapshots[0]!] })
    expect(wrapper.findAll('tbody tr[data-material]')).toHaveLength(2)
    expect((wrapper.get('input[type="checkbox"]').element as HTMLInputElement).disabled).toBe(true)
    wrapper.unmount()
  })
})
