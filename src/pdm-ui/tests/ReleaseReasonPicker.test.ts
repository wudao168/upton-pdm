import { mount } from '@vue/test-utils'
import { describe, expect, it, vi } from 'vitest'
import { defineComponent, ref } from 'vue'
import ReleaseReasonPicker from '../src/components/ReleaseReasonPicker.vue'
import { groupedReleaseReasons, releaseReasonDraft } from '../src/releaseChangeReasons'

const material = '物料问题 / 交期不满足'
const custom = '设计问题 / custom-12'
const groups = [
  { category: '正式补充', reasons: [{ value: '正式补充', label: '正式补充' }] },
  { category: '物料问题', reasons: [{ value: material, label: '库存交期不足' }] },
  { category: '图纸问题', reasons: [] },
  { category: '设计问题', reasons: [{ value: custom, label: '图面优化' }] },
  { category: '客户原因', reasons: [{ value: '客户原因 / 客户需求变更', label: '客户需求变更' }] },
]
const availability = { allowed: true, status: '已发布 1/2 次', used: 1, active: 0, maximum: 2, validUntil: '' }

describe('发布变更原因', () => {
  it('同一份选中值跨分类保留，键盘跳过空分类，移除标签只删除指定的原因', async () => {
    const selected = ref<string[]>([])
    const wrapper = mount(defineComponent({
      components: { ReleaseReasonPicker },
      setup: () => ({ selected, groups, other: ref(''), availability }),
      template: '<ReleaseReasonPicker v-model="selected" v-model:other="other" :groups="groups" :availability="availability" :disabled-reason="() => false"/>',
    }))
    const tabs = wrapper.findAll('[role="tab"]')
    expect(tabs.map(tab => tab.text())).toEqual(['物料', '设计', '客户'])
    expect(wrapper.findAll('[role="tabpanel"]').filter(panel => panel.isVisible())).toHaveLength(1)
    await wrapper.get('input[value="' + material + '"]').setValue(true)
    await tabs[0].trigger('keydown', { key: 'ArrowRight' })
    expect(tabs[1].attributes('aria-selected')).toBe('true')
    await wrapper.get('input[value="' + custom + '"]').setValue(true)
    expect(selected.value).toEqual([material, custom])
    expect(tabs[0].text()).toContain('1')
    expect(tabs[1].text()).toContain('1')
    expect(wrapper.get('.release-change-reason-summary').text()).toContain('图面优化')
    await tabs[1].trigger('keydown', { key: 'End' })
    expect(tabs[2].attributes('aria-selected')).toBe('true')
    await wrapper.get('[aria-label="取消选择库存交期不足"]').trigger('click')
    expect(selected.value).toEqual([custom])
    expect(tabs[0].text()).not.toContain('1')
    wrapper.unmount()
  })

  it('草稿默认显示已选分类，额度、保存中、已下架选项与计划外入口独立处理', async () => {
    const create = vi.fn()
    const wrapper = mount(ReleaseReasonPicker, { props: {
      groups, availability: { ...availability, allowed: false, status: '次数已用完' },
      modelValue: [custom], other: '', disabledReason: value => value === '正式补充',
      outsideLink: true, onCreateOutside: create,
    } })
    expect(wrapper.get('[role="tab"][aria-selected="true"]').text()).toContain('设计')
    expect(wrapper.get('[value="正式补充"]').attributes('disabled')).toBeDefined()
    expect(wrapper.text()).toContain('次数已用完')
    await wrapper.get('.reason-outside button').trigger('click')
    expect(create).toHaveBeenCalledOnce()
    await wrapper.setProps({ pending: true })
    expect(wrapper.findAll('input').every(input => input.attributes('disabled') !== undefined)).toBe(true)
    await wrapper.setProps({ groups: groups.slice(0, 2), pending: false })
    expect(wrapper.get('[role="tab"][aria-selected="true"]').text()).toContain('物料')
    expect(wrapper.get('[role="alert"]').text()).toContain('停用')
    await wrapper.get('.release-change-reason-summary button').trigger('click')
    expect(wrapper.emitted('update:modelValue')).toEqual([[[]]])
    wrapper.unmount()
  })

  it('按已存原因编码合并同类并保留草稿原值，兼容历史正文、自由输入及旧计划外原因', () => {
    const pack = {
      changeReasonSelections: [
        { categoryCode: 'MaterialIssue', reasonCode: 'LeadTimeUnsatisfied', category: '物料问题', reason: '交期不满足' },
        { categoryCode: 'DesignIssue', reasonCode: 'custom-12', category: '设计问题', reason: '图面优化' },
        { categoryCode: 'MaterialIssue', reasonCode: 'MissedPurchase', category: '物料问题', reason: '物料漏买' },
      ],
    }
    expect(groupedReleaseReasons(pack, { [material]: '库存交期不足' })).toEqual([
      { category: '物料问题', text: '库存交期不足、物料漏买' },
      { category: '设计问题', text: '图面优化' },
    ])
    expect(releaseReasonDraft(pack)).toEqual({ selected: [material, custom, '物料问题 / 物料漏买'], other: '' })
    expect(groupedReleaseReasons({ changeReason: ' 正式补充；其他 / custom-loss-reorder' })).toEqual([
      { category: '发布性质', text: '正式补充' }, { category: '计划外', text: '丢失补订' },
    ])
    expect(releaseReasonDraft({ changeReason: '其他 / 现场 / 临时维修' })).toEqual({ selected: ['其他'], other: '现场 / 临时维修' })
    expect(releaseReasonDraft({ changeReason: '其他 / custom-tooling' })).toEqual({ selected: ['其他 / custom-tooling'], other: '' })
  })
})
