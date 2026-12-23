import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus, { ElMessage as toastMessage } from 'element-plus'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import AppHeader from '../src/components/AppHeader.vue'
import { resetGlobalStatusContentCacheForTests } from '../src/globalStatusContent'
import { clearGlobalStatus, ElMessage, globalStatus } from '../src/statusMessage'

const wrappers: ReturnType<typeof mount>[] = []
function header() {
  const wrapper = mount(AppHeader, {
    attachTo: document.body,
    props: { online: true, userName: '工程师', username: 'engineer' },
    global: { plugins: [ElementPlus] },
  })
  wrappers.push(wrapper)
  return wrapper
}
beforeEach(() => {
  vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new Error('offline test')))
})
afterEach(() => {
  clearGlobalStatus()
  wrappers.splice(0).forEach(wrapper => wrapper.unmount())
  vi.useRealTimers()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  resetGlobalStatusContentCacheForTests()
  document.body.innerHTML = ''
})

describe('global operation status', () => {
  it.each([
    ['crypto.randomUUID is not a function', '生成校验标识失败'],
    ['Failed to fetch', '无法连接服务器'],
    ['Cannot read properties of undefined', '页面处理失败'],
    ['Unhandled operation exception', '操作未完成'],
  ])('renders technical errors in Chinese: %s', async (original, expected) => {
    const diagnostics = vi.spyOn(console, 'error').mockImplementation(() => {})
    const wrapper = header()
    ElMessage.error(original)
    await flushPromises()
    expect(wrapper.get('.pdm-global-status.is-error').text()).toContain(expected)
    expect(wrapper.text()).not.toContain(original)
    expect(diagnostics).toHaveBeenCalledWith('操作异常原文：', original)
  })
  it('clears old page status and restores the idle animation without suppressing new messages', async () => {
    const wrapper = header()
    const old = ElMessage.success('旧页面的状态')
    clearGlobalStatus()
    await flushPromises()
    expect(wrapper.find('.pdm-global-status.is-idle').exists()).toBe(true)
    expect(wrapper.text()).not.toContain('旧页面的状态')
    ElMessage.success('新页面的状态')
    old.close()
    await flushPromises()
    expect(wrapper.get('[role="status"]').text()).toBe('新页面的状态')
  })
  it('shows sourced local content instead of the UPTON animation while idle', async () => {
    vi.useFakeTimers()
    const interval = vi.spyOn(globalThis, 'setInterval')
    const wrapper = header()
    expect(wrapper.get('.pdm-global-status').text()).toContain('瀚海经年到，交河出塞流。')
    expect(wrapper.get('.pdm-global-status').text()).toContain('唐·王维《送平澹然判官》')
    expect(wrapper.get('.pdm-global-status').element.tagName).toBe('BUTTON')
    expect(wrapper.find('.pdm-global-status__letter').exists()).toBe(false)
    expect(wrapper.findComponent({ name: 'ElPopover' }).exists()).toBe(true)
    const result = ElMessage.success('BOM已保存')
    await flushPromises()
    expect(wrapper.get('.pdm-global-status').text()).toBe('成功BOM已保存')
    result.close()
    await flushPromises()
    expect(wrapper.get('.pdm-global-status').text()).toContain('瀚海经年到，交河出塞流。')
    expect(interval).toHaveBeenCalledWith(expect.any(Function), 600_000)
  })

  it('sits immediately before the date and persists without a toast or timeout', async () => {
    vi.useFakeTimers()
    const toast = vi.spyOn(toastMessage, 'success')
    const wrapper = header()
    const message = 'BOM已保存；CAD来源物料的变更已进入SolidWorks待写回队列'
    ElMessage.success(message)
    await wrapper.vm.$nextTick()
    expect(wrapper.get('.pdm-global-status').element.nextElementSibling?.classList.contains('pdm-header-clock')).toBe(true)
    expect(wrapper.get('[role="status"]').text()).toBe(message)
    expect(toast).not.toHaveBeenCalled()
    await vi.advanceTimersByTimeAsync(60_000)
    expect(wrapper.get('[role="status"]').text()).toBe(message)
    await wrapper.setProps({ notificationCount: 2 })
    expect(wrapper.get('[role="status"]').text()).toBe(message)
  })

  it.each(['success', 'warning', 'error', 'info'] as const)('shows %s with the correct color class and full text', async type => {
    const wrapper = header()
    const text = '完整操作结果；'.repeat(30)
    ElMessage[type](text)
    await flushPromises()
    const button = wrapper.get('.pdm-global-status')
    expect(button.classes()).toContain(`is-${type}`)
    expect(button.attributes('title')).toBe(text)
    await button.trigger('click')
    await flushPromises()
    expect(document.querySelector('.pdm-global-status-detail p')?.textContent).toBe(text)
  })

  it('replaces the latest status and does not let an old handle clear a newer result', async () => {
    const wrapper = header()
    const old = ElMessage.success('已保存')
    ElMessage.error('保存失败')
    old.close()
    await flushPromises()
    expect(wrapper.get('[role="status"]').text()).toBe('保存失败')
  })

  it('clears status on account change and logout', async () => {
    const wrapper = header()
    ElMessage.success('当前用户的操作结果')
    await wrapper.setProps({ username: 'another-user' })
    expect(globalStatus.value).toBeUndefined()
    ElMessage.info('另一个用户的状态')
    await wrapper.setProps({ userName: '' })
    expect(globalStatus.value).toBeUndefined()
    expect(wrapper.find('.pdm-global-status').exists()).toBe(false)
  })

  it('retains the existing toast in login or standalone windows without a header', () => {
    const toast = vi.spyOn(toastMessage, 'error').mockReturnValue({ close: vi.fn() })
    ElMessage.error('登录失败')
    expect(toast).toHaveBeenCalledWith('登录失败')
    expect(globalStatus.value).toBeUndefined()
  })

  it('keeps completed dialog operations visible on the page while the closing dialog still exists', async () => {
    const wrapper=header()
    const overlay=document.createElement('div');overlay.className='el-overlay';overlay.innerHTML='<section class="el-dialog"><div class="el-dialog__body">正在关闭的套件窗口</div></section>';document.body.append(overlay)
    ElMessage.success('已确认添加套件',{scope:'page'});await flushPromises()
    expect(wrapper.get('.pdm-global-status').text()).toContain('已确认添加套件')
    expect(overlay.querySelector('.pdm-dialog-status')).toBeNull()
    overlay.remove();await flushPromises()
    expect(wrapper.get('.pdm-global-status').text()).toContain('已确认添加套件')
  })
  it('shows operation feedback inside the topmost open dialog instead of the page header', async () => {
    const wrapper = header()
    const dialog = document.createElement('section')
    dialog.className = 'el-dialog'
    dialog.innerHTML = '<header class="el-dialog__header">新建部门</header><div class="el-dialog__body">表单内容</div>'
    const overlay = document.createElement('div')
    overlay.className = 'el-overlay'
    overlay.append(dialog)
    document.body.append(overlay)

    const result = ElMessage.warning('请完整填写组织资料')
    await flushPromises()

    const status = dialog.querySelector('.pdm-dialog-status')
    expect(status?.textContent).toContain('提醒请完整填写组织资料')
    expect(status?.nextElementSibling).toBe(dialog.querySelector('.el-dialog__body'))
    expect(wrapper.find('.pdm-global-status.is-idle').exists()).toBe(true)
    expect(globalStatus.value).toBeUndefined()
    result.close()
    expect(dialog.querySelector('.pdm-dialog-status')).toBeNull()
  })

  it.each(['hide', 'aria', 'leave', 'remove'])('clears dialog feedback when its editing session ends: %s', async method => {
    header()
    const overlay = document.createElement('div')
    overlay.className = 'el-overlay'
    overlay.innerHTML = '<section class="el-dialog"><header>人员分配</header><div class="el-dialog__body">表单</div></section>'
    document.body.append(overlay)
    const dialog = overlay.querySelector<HTMLElement>('.el-dialog')!
    ElMessage.success('上一次人员分配已保存')
    expect(dialog.querySelector('.pdm-dialog-status')).not.toBeNull()
    if (method === 'hide') overlay.style.display = 'none'
    else if (method === 'aria') overlay.setAttribute('aria-hidden', 'true')
    else if (method === 'leave') overlay.classList.add('dialog-fade-leave-active')
    else overlay.remove()
    await flushPromises()
    expect(dialog.querySelector('.pdm-dialog-status')).toBeNull()
    overlay.style.display = ''
    overlay.removeAttribute('aria-hidden')
    overlay.classList.remove('dialog-fade-leave-active')
    document.body.append(overlay)
    expect(dialog.textContent).not.toContain('上一次人员分配已保存')
    ElMessage.warning('本次请选择人员')
    expect(dialog.querySelector('.pdm-dialog-status')?.textContent).toContain('本次请选择人员')
  })
})


describe('消息抽屉内联反馈', () => {
  it('在已读筛选右侧显示并替换消息，关闭抽屉时清除', async () => {
    const overlay = document.createElement('div')
    overlay.className = 'el-overlay'
    overlay.innerHTML = '<section class="el-drawer pdm-message-drawer"><header>消息</header><div class="el-drawer__body"><div class="pdm-task-toolbar"><label>显示已读记录</label><div data-pdm-dialog-status-host></div></div></div></section>'
    document.body.append(overlay)
    const dialog = overlay.querySelector<HTMLElement>('.el-drawer')!
    const host = dialog.querySelector('[data-pdm-dialog-status-host]')!
    // 收放动效的视觉副本不能截获真实操作结果。
    const ghost = document.createElement('div')
    ghost.setAttribute('data-pdm-genie-layer', '')
    ghost.innerHTML = '<div class="el-overlay"><section class="el-drawer pdm-message-drawer" data-pdm-genie-snapshot><div data-pdm-dialog-status-host></div></section></div>'
    document.body.append(ghost)
    const old = ElMessage.success('待办任务已刷新')
    expect(ghost.querySelector('.pdm-dialog-status')).toBeNull()
    expect(dialog.querySelector(':scope > .pdm-dialog-status')).toBeNull()
    expect(host.querySelector('.is-inline')?.textContent).toContain('待办任务已刷新')
    ElMessage.error('刷新失败，请稍后重试')
    old.close()
    expect(host.querySelectorAll('.pdm-dialog-status')).toHaveLength(1)
    expect(host.querySelector('[role="alert"]')?.textContent).toContain('刷新失败')
    overlay.style.display = 'none'
    await flushPromises()
    expect(host.children).toHaveLength(0)
  })
})
