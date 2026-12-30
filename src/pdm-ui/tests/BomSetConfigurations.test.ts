import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import type { BomSetConfigurationSheet, BomSetPreview } from '../src/bomSetConfigurations'
import BomSetConfigurations from '../src/components/BomSetConfigurations.vue'

function sheet(): BomSetConfigurationSheet {
  const item = { id: 'a', sequence: 1, drawingNumber: 'A', name: '气缸', quantity: 4, unit: '001', revision: 'A', complete: true }
  return {
    demandSets: 3, revision: 2, bomFingerprint: 'bom-2',
    availableItems: [item, { ...item, id: 'b', sequence: 2, drawingNumber: 'B', name: '支架' }],
    configurations: [
      { id: 'standard', name: '标准配置', sets: 3, publishedSets: 1, items: [
        { bomItemId: 'a', quantity: 2, bomQuantity: 2 },
        { bomItemId: 'b', quantity: 3, bomQuantity: 4 },
      ] },
    ],
  }
}
function open(source: BomSetConfigurationSheet, mode: 'edit' | 'release' = 'edit', readonly = false) {
  return mount(BomSetConfigurations, {
    props: { mode, sheet: source, readonly, canRelease: true },
    global: { stubs: {
      ElDrawer: { template: '<section><slot/><footer><slot name="footer"/></footer></section>' },
      ElPagination: true,
      SearchField: { template: '<span><slot/></span>' },
    } },
  })
}
const button = (wrapper: ReturnType<typeof open>, text: string) => wrapper.findAll('button').find(item => item.text() === text)!

describe('BOM 单套配置', () => {
  it('从配置返回时丢弃未保存修改并作废旧的抵扣预览', async () => {
    const wrapper = open(sheet(), 'release')
    await button(wrapper, '预览抵扣').trigger('click')
    await wrapper.setProps({ preview: { scope: 'StandardFormal', previewKey: 'previous', rows: [] } })
    await button(wrapper, '单套配置').trigger('click')
    expect(wrapper.emitted('mode')).toEqual([['edit']])
    await wrapper.setProps({ mode: 'edit' })
    await wrapper.get('[aria-label="配置名称"]').setValue('不应保存')
    await button(wrapper, '返回').trigger('click')
    expect(wrapper.emitted('mode')).toEqual([['edit'], ['release']])
    await wrapper.setProps({ mode: 'release' })
    expect(wrapper.text()).toContain('标准配置')
    expect(wrapper.text()).not.toContain('不应保存')
    expect(wrapper.emitted('save')).toBeUndefined()
    expect(wrapper.find('[aria-label="按套发布抵扣明细"]').exists()).toBe(false)
    expect(button(wrapper, '下一步').attributes()).toHaveProperty('disabled')
    wrapper.unmount()
  })

  it('没有建单权限时仍按配置总套数查看，按原有权限维护单套配置', async () => {
    const wrapper = open(sheet(), 'release')
    await wrapper.setProps({ canRelease: false })
    expect(button(wrapper, '预览抵扣')).toBeUndefined()
    expect(button(wrapper, '下一步')).toBeUndefined()
    expect(wrapper.find('[aria-label="本次发布套数"]').exists()).toBe(false)
    expect(wrapper.get('tbody tr').findAll('td').at(-1)?.text()).toBe('6')
    await button(wrapper, '单套配置').trigger('click')
    await wrapper.setProps({ mode: 'edit' })
    expect(button(wrapper, '保存')).toBeDefined()
    await wrapper.setProps({ readonly: true })
    expect(button(wrapper, '保存')).toBeUndefined()
    expect(button(wrapper, '返回')).toBeDefined()
    wrapper.unmount()
  })

  it('分配套数后独立保存每套选料和数量，保留原 BOM 与已发配置', async () => {
    const data = sheet()
    const wrapper = open(data)
    expect(button(wrapper, '移除配置').attributes()).toHaveProperty('disabled')
    await wrapper.get('[aria-label="配置需求套数"]').setValue(2)
    expect(button(wrapper, '保存').attributes()).toHaveProperty('disabled')
    await button(wrapper, '复制配置').trigger('click')
    await wrapper.get('[aria-label="配置名称"]').setValue('特殊配置')
    await wrapper.get('[aria-label="纳入 B"]').setValue(false)
    await wrapper.get('[aria-label="单套数量 A"]').setValue(1.5)
    expect(wrapper.get('[role=alert]').text()).toContain('整数')
    await wrapper.get('[aria-label="单套数量 A"]').setValue(1)
    await button(wrapper, '保存').trigger('click')
    expect(wrapper.emitted('save')?.[0]?.[0]).toEqual({
      demandSets: 3, revision: 2, bomFingerprint: 'bom-2',
      configurations: [
        { name: '标准配置', id: 'standard', sets: 2, items: [{ bomItemId: 'a', quantity: 2 }, { bomItemId: 'b', quantity: 3 }] },
        { name: '特殊配置', id: expect.any(String), sets: 1, items: [{ bomItemId: 'a', quantity: 1 }] },
      ],
    })
    expect(data).toEqual(sheet())
    wrapper.unmount()
  })

  it('更新预览只采纳勾选的差异，保留手工单套量，确认移除失效行', async () => {
    const data = sheet()
    data.configurations[0].items.push({ bomItemId: 'old', drawingNumber: 'C', quantity: 1 })
    const wrapper = open(data)
    expect(button(wrapper, '保存').attributes()).toHaveProperty('disabled')
    await button(wrapper, '从 BOM 更新').trigger('click')
    expect(wrapper.get<HTMLInputElement>('[aria-label="应用更新 A"]').element.checked).toBe(true)
    expect(wrapper.get<HTMLInputElement>('[aria-label="应用更新 B"]').element.checked).toBe(false)
    expect(wrapper.get<HTMLInputElement>('[aria-label="应用更新 C"]').element.checked).toBe(true)
    await button(wrapper, '应用更新').trigger('click')
    await button(wrapper, '保存').trigger('click')
    expect(wrapper.emitted('save')?.[0]?.[0]).toMatchObject({
      configurations: [{ items: [{ bomItemId: 'a', quantity: 4 }, { bomItemId: 'b', quantity: 3 }] }],
    })
    wrapper.unmount()
  })

  it('只读时仅展示配置，已按套发布的数量不可少配', async () => {
    const wrapper = open(sheet(), 'edit', true)
    expect(wrapper.text()).toContain('V02')
    expect(wrapper.find('input[type=number]').exists()).toBe(false)
    expect(wrapper.find('input[type=checkbox]:enabled').exists()).toBe(false)
    expect(button(wrapper, '保存')).toBeUndefined()
    expect(button(wrapper, '新增配置')).toBeUndefined()
    wrapper.unmount()
  })

  it('更换料号后展示原值并阻断旧配置发布，须在 BOM 重新核对保存', async () => {
    const data = sheet()
    data.bomChanged = true
    data.configurations[0].items[0].drawingNumber = '已替换料号'
    const editor = open(data)
    expect(editor.get('tbody').text()).toContain('原值 已替换料号')
    expect(button(editor, '保存').attributes()).not.toHaveProperty('disabled')
    editor.unmount()
    const release = open(data, 'release')
    expect(release.get('[role=alert]').text()).toContain('核对并保存')
    expect(button(release, '预览抵扣').attributes()).toHaveProperty('disabled')
    expect(button(release, '下一步').attributes()).toHaveProperty('disabled')
    release.unmount()
  })

  it('仅在核对当前配置和套数后继续发布，已全额抵扣也可确认', async () => {
    const wrapper = open(sheet(), 'release')
    const count = wrapper.get('[aria-label="本次发布套数"]')
    await count.setValue(3)
    expect(button(wrapper, '预览抵扣').attributes()).toHaveProperty('disabled')
    await count.setValue(2)
    expect(wrapper.get('tbody tr td:last-child').text()).toBe('4')
    await button(wrapper, '预览抵扣').trigger('click')
    const request = { configurationId: 'standard', revision: 2, bomFingerprint: 'bom-2', sets: 2 }
    expect(wrapper.emitted('preview')?.[0]?.[0]).toEqual(request)
    const preview: BomSetPreview = { previewKey: 'snapshot', scope: 'StandardSupplement', rows: [{
      materialKey: 'A|001', materialCode: 'A', name: '气缸', unit: '001', batchQuantity: 4, targetQuantity: 6,
      creditedQuantity: 4, publishedQuantity: 6, quantity: 0, sourceBomItemIds: ['a'],
    }] }
    await wrapper.setProps({ preview })
    expect(wrapper.get('[role=status]').text()).toContain('已满足本批需求')
    expect(wrapper.get('tbody tr').text()).toContain('个')
    await button(wrapper, '下一步').trigger('click')
    expect(wrapper.emitted('release')?.[0]?.[0]).toEqual({ ...request, previewKey: 'snapshot' })
    await count.setValue(1)
    expect(button(wrapper, '下一步').attributes()).toHaveProperty('disabled')
    expect(wrapper.find('[aria-label="按套发布抵扣明细"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('审批占用与已满足分开，整批暂不可继续，重新预览后恢复', async () => {
    const wrapper = open(sheet(), 'release')
    await button(wrapper, '预览抵扣').trigger('click')
    const preview: BomSetPreview = { previewKey: 'reserved', scope: 'StandardSupplement', rows: [
      { materialKey: 'A|001', materialCode: 'A', name: '气缸', unit: '001', batchQuantity: 2, targetQuantity: 60,
        creditedQuantity: 58, publishedQuantity: 58, inReviewQuantity: 2, quantity: 0, sourceBomItemIds: ['a'] },
      { materialKey: 'B|001', materialCode: 'B', name: '支架', unit: '001', batchQuantity: 2, targetQuantity: 2,
        creditedQuantity: 0, publishedQuantity: 0, quantity: 2, sourceBomItemIds: ['b'] },
    ] }
    await wrapper.setProps({ preview })
    expect(wrapper.get('.bom-quantity-summary').text()).toContain('需求数量 62已发布数量 58审批中数量 2待发布数量 2')
    expect(wrapper.get('[role=status]').text()).toContain('处理在途发布包')
    expect(wrapper.get('[role=status]').text()).not.toMatch(/已满足|本次下发/)
    expect(wrapper.get('tbody tr').findAll('td').slice(-4).map(td => td.text())).toEqual(['60', '58', '2', '0'])
    expect(button(wrapper, '下一步').attributes()).toHaveProperty('disabled')
    await button(wrapper, '下一步').trigger('click')
    expect(wrapper.emitted('release')).toBeUndefined()
    await button(wrapper, '预览抵扣').trigger('click')
    await wrapper.setProps({ preview: { ...preview, previewKey: 'after', rows: preview.rows.map(row =>
      ({ ...row, publishedQuantity: row.publishedQuantity + (row.inReviewQuantity ?? 0), inReviewQuantity: 0 })) } })
    expect(wrapper.get('[role=status]').text()).toContain('已满足 1 项')
    expect(button(wrapper, '下一步').attributes()).not.toHaveProperty('disabled')
    wrapper.unmount()
  })
})

it('按套发布不得换算历史总量', async () => {
  const source = sheet()
  source.availableItems[0]!.sourceQuantityState = { history: { code:'A', mother:'M', version:'A1', importedAt:'2026-12-30', total:4 } }
  const wrapper = open(source, 'release')
  try {
    expect(wrapper.text()).toContain('不可按套换算')
    expect(button(wrapper, '预览抵扣').attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain('按原始总量')
  } finally { wrapper.unmount() }
})
