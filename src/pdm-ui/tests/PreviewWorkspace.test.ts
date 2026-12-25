import { mount } from '@vue/test-utils'
import { nextTick } from 'vue'
import { describe, expect, it, vi } from 'vitest'
import PreviewWorkspace from '../src/components/PreviewWorkspace.vue'
import { findComponentBomMatches } from '../src/previewComponent'
import type { BomItem, DocumentNode } from '../src/types'

const selected: DocumentNode = {
  id: 'node-1',
  documentId: 'document-1',
  drawingNumber: 'SHF20-20211227114217544',
  name: 'SHF20-20211227114217544',
  fileName: 'SHF20-20211227114217544.SLDPRT',
  kind: 'Part',
  configuration: 'Default',
  quantity: 1,
  version: 'W2',
  status: 'Normal',
  children: [],
}

const bomItem: BomItem = {
  id: 'bom-item-1',
  kind: 'Standard',
  sequence: 1,
  drawingNumber: '01020014733',
  name: '导向轴支座',
  quantity: 1,
  unit: '个',
  specification: 'SHF20',
  brand: '美亚特',
  material: '6061',
  revision: 'W2',
  complete: true,
  sourceDocumentId: 'document-1',
}

describe('PreviewWorkspace', () => {
  it('原生右键与左键属性栏传递同一受控零件，权限变化后禁止再次操作', async () => {
    const child = { ...selected, instancePath: 'left-1/SHF20-20211227114217544-3' }
    const assembly = { ...selected, documentId: 'assembly', kind: 'Assembly' as const, fileName: 'ROOT.SLDASM', children: [child] }
    const postMessage = vi.fn()
    vi.stubGlobal('chrome', { webview: { postMessage } })
    const wrapper = mount(PreviewWorkspace, { props: { selected: assembly, related: [], desktopAvailable: true,
      canLocateComponentBom: true, readableDocumentIds: new Set([child.documentId!]) } })
    try {
      const name = 'ROOT/Default/left-1~Default/SHF20-20211227114217544-3~Default'
      const send = (extra: object = {}) => window.dispatchEvent(new CustomEvent('pdm-preview-component', {
        detail: { documentId: 'assembly', versionId: 'version-1', name, configuration: 'Default', ...extra },
      }))
      const button = (label: string) => wrapper.findAll('button').find(item => item.text() === label)
      await button('加载交互预览')!.trigger('click')
      window.dispatchEvent(new CustomEvent('pdm-preview-status', { detail: { state: 'ready' } }))
      window.dispatchEvent(new CustomEvent('pdm-solidworks-capability', { detail: { available: true } }))
      send({ menuId: 7 })
      await nextTick()
      expect(postMessage).toHaveBeenCalledWith({ type: 'preview-component-menu', payload: {
        id: '7', title: child.drawingNumber, documentId: 'assembly', versionId: 'version-1', open: true, bom: true,
      } })
      send({ action: 'open' })
      expect(wrapper.emitted('open')).toEqual([[child, 'LatestReadOnly', undefined]])
      const actions = wrapper.get('.pdm-solidworks-actions')
      expect(actions.get('button[title="只读打开所选图档的最新受控版本"]').text()).toBe('打开图纸')
      expect(actions.find('button[aria-label="全屏预览"]').exists()).toBe(true)
      await button('转到BOM')!.trigger('click')
      send({ action: 'bom' })
      expect(wrapper.emitted('locateComponentBom')).toEqual([[child, name, 'assembly'], [child, name, 'assembly']])
      await wrapper.setProps({ readableDocumentIds: new Set() })
      send({ action: 'bom' })
      expect(wrapper.emitted('locateComponentBom')).toHaveLength(2)
      expect(button('打开图纸')).toBeUndefined()
    } finally {
      wrapper.unmount()
      vi.unstubAllGlobals()
    }
  })

  it('BOM 按实际装配实例和配置匹配，保留无法区分的候选', () => {
    const other = { kind: 'Standard' as const, item: { ...bomItem, id: 'other', sourceConfiguration: 'Default', sourceInstancePath: 'roots/b/branch-1/shf-3' } }
    const exact = { kind: 'Standard' as const, item: { ...other.item, id: 'exact', sourceInstancePath: 'roots/a/branch-1/shf-3' } }
    const variant = { kind: 'Standard' as const, item: { ...other.item, id: 'variant', sourceConfiguration: 'Variant' } }
    expect(findComponentBomMatches([other, exact, variant], selected, 'root/Default/branch-1~Default/shf-3~Default', 'a')).toEqual([exact])
    expect(findComponentBomMatches([other, exact, variant], selected, 'shf', 'a')).toEqual([other, exact])
    expect(findComponentBomMatches([variant], selected, 'shf', 'a')).toEqual([])
  })

  it('按原生组件事件显示已授权的零件属性，保持总装预览及操作对象', async () => {
    const child = { ...selected, instancePath: 'ROOT/SHF20-20211227114217544-3', drawingVersion: 'V4' }
    const branch = (id: string, part: DocumentNode): DocumentNode => ({
      ...selected, id, instancePath: 'ROOT/' + id, kind: 'Assembly', children: [part],
    })
    const sameName = { ...child, documentId: 'other-doc', drawingVersion: 'V7' }
    const assembly: DocumentNode = { ...selected, id: 'root', documentId: 'root-doc', kind: 'Assembly',
      drawingNumber: 'ROOT', fileName: 'ROOT.SLDASM', children: [branch('left-1', child), branch('right-1', sameName)] }
    const wrapper = mount(PreviewWorkspace, { props: { selected: assembly, related: [], desktopAvailable: true,
      readableDocumentIds: new Set([child.documentId!]), bomItemForNode: () => bomItem } })
    const properties = () => wrapper.get('[aria-label="图档属性"]').text()
    const select = async (name: string, documentId = 'root-doc') => {
      window.dispatchEvent(new CustomEvent('pdm-preview-component', { detail: { documentId, name, configuration: 'Default' } }))
      await nextTick()
    }
    await wrapper.findAll('button').find(b=>b.text()==='加载交互预览')!.trigger('click')
    window.dispatchEvent(new CustomEvent('pdm-preview-status', { detail: { state: 'ready' } }))
    await select('shf20-20211227114217544-3~Default', 'previous-doc')
    expect(properties()).toContain('ROOT')
    await select('shf20-20211227114217544-3~Default')
    expect(wrapper.text()).toContain('所选零件暂无可查看的关联图档')
    await select('ROOT/Default/left-1~Default/shf20-20211227114217544-3~Default')
    expect(properties()).toContain('导向轴支座')
    expect(properties()).not.toContain('V4')
    expect(properties()).not.toContain('图纸版本')
    expect(properties()).not.toContain('发布版本')
    expect(wrapper.text()).not.toContain('选中零件属性')
    expect(wrapper.emitted('preview')).toHaveLength(1)
    expect(wrapper.props('selected')).toEqual(assembly)
    await wrapper.setProps({ readableDocumentIds: new Set<string>() })
    expect(wrapper.text()).toContain('所选零件暂无可查看的关联图档')
    expect(wrapper.text()).not.toContain('导向轴支座')
    await select('')
    expect(properties()).toContain('ROOT')
    wrapper.unmount()
  })

  it('全屏与还原保留同一个预览节点，Esc和离开页面可退出', async () => {
    const wrapper = mount(PreviewWorkspace, { props: { selected, related: [], desktopAvailable: true, active: true } })
    const slot = wrapper.get('.pdm-embedded-preview-slot').element
    await wrapper.get('button[aria-label="全屏预览"]').trigger('click')
    expect(wrapper.classes()).toContain('is-maximized')
    expect(wrapper.get('.pdm-embedded-preview-slot').element).toBe(slot)
    expect(wrapper.get('button[aria-label="还原预览"]').attributes('aria-pressed')).toBe('true')
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }))
    await nextTick()
    expect(wrapper.classes()).not.toContain('is-maximized')
    await wrapper.get('button[aria-label="全屏预览"]').trigger('click')
    await wrapper.get('button[aria-label="还原预览"]').trigger('click')
    expect(wrapper.classes()).not.toContain('is-maximized')
    await wrapper.get('button[aria-label="全屏预览"]').trigger('click')
    await wrapper.setProps({ active: false })
    expect(wrapper.classes()).not.toContain('is-maximized')
    expect(wrapper.get('.pdm-embedded-preview-slot').element).toBe(slot)
    expect(wrapper.emitted('open')).toBeUndefined()
    expect(wrapper.emitted('preview')).toBeUndefined()
    wrapper.unmount()
  })
  it('总装只有打开最新入口且始终发送只读请求', async () => {
    const assembly = { ...selected, kind: 'Assembly' as const, fileName: 'ROOT.SLDASM' }
    const wrapper = mount(PreviewWorkspace, { props: { selected: assembly, related: [], desktopAvailable: true, canEditDocuments: true } })
    window.dispatchEvent(new CustomEvent('pdm-solidworks-capability', { detail: { available: true } }))
    await nextTick()
    expect(wrapper.find('.pdm-solidworks-actions').findAll('button:not(.pdm-preview-maximize)')).toHaveLength(1)
    await wrapper.get('button[aria-label="打开最新"]').trigger('click')
    expect(wrapper.emitted('open')?.[0]).toEqual([assembly, 'LatestReadOnly', undefined])
    wrapper.unmount()
  })
  it('清空离开页面前的打开错误，并忽略页面隐藏期间的状态回调', async () => {
    const wrapper = mount(PreviewWorkspace, { props: { selected, related: [], desktopAvailable: true, active: true } })
    const status = (state: string, message: string) => window.dispatchEvent(new CustomEvent('pdm-solidworks-status', { detail: { state, message } }))
    status('error', '上次打开失败')
    await nextTick()
    expect(wrapper.get('.pdm-solidworks-feedback.is-error').text()).toBe('上次打开失败')
    await wrapper.setProps({ active: false })
    status('error', '后台迟到的错误')
    await wrapper.setProps({ active: true })
    expect(wrapper.find('.pdm-solidworks-feedback').exists()).toBe(false)
    status('loading', '正在等待SolidWorks退出')
    await nextTick()
    expect(wrapper.get('.pdm-solidworks-feedback').classes()).not.toContain('is-error')
    await wrapper.setProps({ selected: { ...selected, id: 'other', documentId: 'other' } })
    expect(wrapper.find('.pdm-solidworks-feedback').exists()).toBe(false)
    wrapper.unmount()
  })

  it('图档属性默认展开，可手动收起并在换图时重新展开', async () => {
    const wrapper = mount(PreviewWorkspace, {
      props: { selected, related: [], bomItem },
    })

    const bar = wrapper.get('.pdm-preview-properties-bar')
    expect(bar.find('.pdm-preview-properties').exists()).toBe(true)
    expect(bar.findAll('.pdm-preview-properties > div')).toHaveLength(8)
    const toggle = bar.get('button[aria-label="收起图档属性"]')
    expect(toggle.text()).toBe('')
    await toggle.trigger('click')
    expect(toggle.attributes('aria-label')).toBe('展开图档属性')
    expect(bar.findAll('.pdm-preview-properties > div')).toHaveLength(2)
    expect(wrapper.find('.pdm-preview-properties-toggle').exists()).toBe(false)
    expect(wrapper.find('button[aria-label="折叠图档属性"]').exists()).toBe(false)
    expect(wrapper.find('button[aria-label="折叠图档信息卡"]').exists()).toBe(false)
    expect(wrapper.find('.pdm-preview-properties-bar__title').exists()).toBe(false)
    expect(wrapper.get('.pdm-preview-properties').attributes('style') ?? '').not.toContain('display: none')
    await wrapper.setProps({ selected: { ...selected, documentId: 'other' } })
    expect(bar.findAll('.pdm-preview-properties > div')).toHaveLength(8)
    wrapper.unmount()
  })

  it('shows the matched BOM material code instead of the document drawing name', () => {
    const wrapper = mount(PreviewWorkspace, {
      props: { selected, related: [], bomItem },
    })

    const materialNumber = wrapper.get('[aria-label="图档属性"] > div:first-child')
    expect(materialNumber.get('dt').text()).toBe('物料编码')
    expect(materialNumber.get('dd').text()).toBe('01020014733')
    const materialName = wrapper.get('[aria-label="图档属性"] > div:nth-child(2)')
    expect(materialName.get('dd').text()).toBe('导向轴支座')
    expect(wrapper.get('.pdm-preview-properties').element).toBeTruthy()
    expect(wrapper.find('.pdm-web-preview-side-controls').exists()).toBe(false)
    expect(wrapper.get('.pdm-preview-state-content').text()).toContain('加载预览')
  })

  it('审核结论栏容器位于保存批注右侧，页面通过 decision-bar 插槽注入结论栏', () => {
    const wrapper = mount(PreviewWorkspace, {
      props: { selected, related: [], bomItem, desktopAvailable: true },
      slots: { 'decision-bar': '<div class="stub-decision">审核结论</div>' },
    })

    const row = wrapper.get('.pdm-preview-markup-row')
    const host = row.get('#drawing-review-decision-host')
    // 行内顺序：批注工具 → 保存批注 → 审核结论栏。
    expect(row.find('.pdm-markup-toolbar').exists()).toBe(true)
    expect(host.element.previousElementSibling?.querySelector('button[aria-label="保存批注"]')?.getAttribute('aria-label')).toBe('保存批注')
    expect(host.get('.stub-decision').text()).toBe('审核结论')
    expect(row.find('button[aria-label="更多"]').exists()).toBe(false)
  })

  it('结论栏容器在预览工具条内，页面通过 decision-bar 插槽把结论栏渲染进去', async () => {
    const wrapper = mount(PreviewWorkspace, {
      attachTo: document.body,
      props: { selected, related: [], bomItem, desktopAvailable: false },
      slots: { 'decision-bar': '<div class="stub-decision">审核结论</div>' },
    })
    await nextTick()

    const host = document.getElementById('drawing-review-decision-host')
    expect(host?.closest('.pdm-preview-markup-row')).toBeTruthy()
    expect(host?.querySelector('.stub-decision')?.textContent).toBe('审核结论')
    wrapper.unmount()
  })

  it('shows only the active markup actions and hides reference and obsolete actions', async () => {
    const postMessage = vi.fn()
    Object.defineProperty(window, 'chrome', {
      configurable: true,
      value: { webview: { postMessage } },
    })
    const wrapper = mount(PreviewWorkspace, {
      props: { selected, related: [], bomItem, desktopAvailable: true, canManageLifecycle: true, canEditDocuments: true },
    })

    const markupToolbar = wrapper.get('[aria-label="图形批注工具"]')
    expect(markupToolbar.findAll('button').map(button => button.attributes('aria-label'))).toEqual([
      '引线批注', '云线批注', '框选批注', '手绘批注',
    ])
    expect(wrapper.findAll('.pdm-preview-command').map(button => button.attributes('aria-label'))).toEqual([
      '全屏预览', '打开最新', '保存批注',
    ])
    expect(wrapper.find('button[aria-label="使用位置"]').exists()).toBe(false)
    expect(wrapper.find('button[aria-label="作废图档"]').exists()).toBe(false)
    // 客户端与网页端一致：图档属性行始终常驻显示，不随桌面预览而隐藏。
    expect(wrapper.get('.pdm-preview-properties-bar').find('[aria-label="图档属性"]').exists()).toBe(true)

    window.dispatchEvent(new CustomEvent('pdm-preview-markup-status', { detail: { state: 'dirty' } }))
    await wrapper.vm.$nextTick()
    expect(wrapper.get('button[aria-label="保存批注"]').classes()).toContain('is-markup-dirty')

    await wrapper.get('button[aria-label="保存批注"]').trigger('click')
    expect(postMessage).toHaveBeenCalledWith({ type: 'preview-host-save-markup', payload: undefined })
  })

  it('审核冻结版本和退回状态都只提供只读打开入口', async () => {
    const wrapper = mount(PreviewWorkspace, {
      props: { selected, related: [], bomItem, desktopAvailable: true, canEditDocuments: true, reviewVersionId: 'review-version-1', reviewRevision: 'W1' },
    })
    window.dispatchEvent(new CustomEvent('pdm-solidworks-capability', { detail: { available: true } }))
    await wrapper.vm.$nextTick()

    expect(wrapper.findAll('.pdm-preview-command').map(button => button.attributes('aria-label'))).toEqual(['全屏预览', '打开审核版', '保存批注'])

    await wrapper.setProps({ reviewEditable: true })

    expect(wrapper.findAll('.pdm-preview-command').map(button => button.attributes('aria-label'))).toEqual(['全屏预览', '打开审核版', '保存批注'])
    expect(wrapper.find('button[aria-label="编辑打开"]').exists()).toBe(false)
  })

  it('shows a local lightweight image and keeps eDrawings behind an explicit action', async () => {
    const postMessage = vi.fn()
    Object.defineProperty(window, 'chrome', {
      configurable: true,
      value: { webview: { postMessage } },
    })
    const wrapper = mount(PreviewWorkspace, {
      props: { selected, related: [], bomItem, desktopAvailable: true },
    })

    expect(postMessage).toHaveBeenCalledWith({
      type: 'lightweight-preview-request',
      payload: { documentId: 'document-1' },
    })
    expect(wrapper.emitted('preview')).toBeUndefined()

    window.dispatchEvent(new CustomEvent('pdm-lightweight-preview-status', {
      detail: { documentId: 'document-1', state: 'ready', dataUrl: 'data:image/jpeg;base64,preview' },
    }))
    await wrapper.vm.$nextTick()
    expect(wrapper.get('.pdm-lightweight-preview-image').attributes('src')).toBe('data:image/jpeg;base64,preview')
    expect(wrapper.get('.pdm-lightweight-preview-stage .pdm-lightweight-preview-controls').text()).toContain('加载交互预览')
    expect(wrapper.text()).toContain('本地轻量预览')

    await wrapper.setProps({ selected: { ...selected, id: 'node-2', documentId: 'document-2', fileName: 'SECOND.SLDPRT' } })
    window.dispatchEvent(new CustomEvent('pdm-lightweight-preview-status', {
      detail: { documentId: 'document-1', state: 'ready', dataUrl: 'data:image/jpeg;base64,stale' },
    }))
    await wrapper.vm.$nextTick()
    expect(wrapper.find('.pdm-lightweight-preview-image').exists()).toBe(false)
    expect(wrapper.emitted('preview')).toBeUndefined()

    const interactionButton = wrapper.findAll('button').find(button => button.text() === '加载交互预览')
    expect(interactionButton).toBeTruthy()
    await interactionButton!.trigger('click')
    expect(wrapper.emitted('preview')?.[0]?.[0]).toMatchObject({ documentId: 'document-2' })
  })

  it('keeps loading the following documents after the first interactive load in the client', async () => {
    const postMessage = vi.fn()
    Object.defineProperty(window, 'chrome', {
      configurable: true,
      value: { webview: { postMessage } },
    })
    const wrapper = mount(PreviewWorkspace, {
      props: { selected, related: [], bomItem, desktopAvailable: true },
    })

    await wrapper.findAll('button').find(button => button.text() === '加载交互预览')!.trigger('click')
    expect(wrapper.emitted('preview')?.[0]?.[0]).toMatchObject({ documentId: 'document-1' })

    await wrapper.setProps({ selected: { ...selected, id: 'node-2', documentId: 'document-2', fileName: 'SECOND.SLDPRT' } })
    await wrapper.vm.$nextTick()
    expect(wrapper.emitted('preview')?.[1]?.[0]).toMatchObject({ documentId: 'document-2' })
    expect(wrapper.findAll('button').some(button => button.text() === '加载交互预览')).toBe(false)

    wrapper.unmount()
  })

  it('审核版本变化不自动重开eDrawings，主动加载后仍可预览冻结版本', async () => {
    const postMessage = vi.fn()
    Object.defineProperty(window, 'chrome', { configurable: true, value: { webview: { postMessage } } })
    const drawing = { ...selected, kind: 'Drawing' as const, fileName: 'FIRST.SLDDRW' }
    const wrapper = mount(PreviewWorkspace, { props: { selected: drawing, related: [], desktopAvailable: true } })
    await wrapper.findAll('button').find(button => button.text() === '加载交互预览')!.trigger('click')
    expect(wrapper.emitted('preview')).toHaveLength(1)
    postMessage.mockClear()
    await wrapper.setProps({ reviewVersionId: 'frozen-drawing', reviewRevision: 'W2' })
    expect(wrapper.emitted('preview')).toHaveLength(1)
    expect(postMessage).toHaveBeenCalledWith({ type: 'preview-host-hide', payload: undefined })
    expect(wrapper.get('.pdm-embedded-preview-slot').attributes('data-preview-state')).toBe('idle')
    await wrapper.setProps({ active: false })
    await wrapper.setProps({ active: true })
    expect(wrapper.emitted('preview')).toHaveLength(1)
    await wrapper.findAll('button').find(button => button.text() === '加载交互预览')!.trigger('click')
    expect(wrapper.emitted('preview')?.[1]).toEqual([drawing, 'frozen-drawing', 'W2'])
    await wrapper.setProps({ reviewVersionId: 'approved-result' })
    expect(wrapper.emitted('preview')).toHaveLength(2)
    await wrapper.setProps({ reviewVersionId: '' })
    expect(wrapper.emitted('preview')).toHaveLength(2)
    wrapper.unmount()
  })

  it('suspends the client preview instead of releasing it when the tab is left', async () => {
    const postMessage = vi.fn()
    Object.defineProperty(window, 'chrome', {
      configurable: true,
      value: { webview: { postMessage } },
    })
    const wrapper = mount(PreviewWorkspace, {
      props: { selected, related: [], bomItem, desktopAvailable: true, active: true },
    })
    postMessage.mockClear()

    await wrapper.setProps({ active: false })
    await wrapper.vm.$nextTick()
    expect(postMessage).toHaveBeenCalledWith({ type: 'preview-host-suspend', payload: undefined })
    expect(postMessage).not.toHaveBeenCalledWith({ type: 'preview-host-hide', payload: undefined })

    wrapper.unmount()
  })

  it('does not restore a suspended native preview from stale bounds while another tab is active', async () => {
    const postMessage = vi.fn()
    Object.defineProperty(window, 'chrome', {
      configurable: true,
      value: { webview: { postMessage } },
    })
    const wrapper = mount(PreviewWorkspace, {
      props: { selected, related: [], bomItem, desktopAvailable: true, active: true },
    })
    vi.spyOn(wrapper.get('.pdm-embedded-preview-slot').element, 'getBoundingClientRect').mockReturnValue({
      left: 100, top: 100, right: 500, bottom: 500, width: 400, height: 400,
    } as DOMRect)

    await wrapper.setProps({ active: false })
    postMessage.mockClear()
    window.dispatchEvent(new Event('resize'))
    await new Promise(resolve => setTimeout(resolve, 30))
    expect(postMessage.mock.calls.some(([message]) => message.type === 'preview-host-bounds' || message.type === 'preview-host-resume')).toBe(false)

    await wrapper.setProps({ active: true })
    await new Promise(resolve => setTimeout(resolve, 30))
    expect(postMessage).toHaveBeenCalledWith({ type: 'preview-host-resume', payload: undefined })
    expect(postMessage.mock.calls.some(([message]) => message.type === 'preview-host-bounds')).toBe(true)
    wrapper.unmount()
  })

  it('waits until the documents tab is active before opening a different selected document', async () => {
    const postMessage = vi.fn()
    Object.defineProperty(window, 'chrome', {
      configurable: true,
      value: { webview: { postMessage } },
    })
    const wrapper = mount(PreviewWorkspace, {
      props: { selected, related: [], bomItem, desktopAvailable: true, active: true },
    })
    await wrapper.findAll('button').find(button => button.text() === '加载交互预览')!.trigger('click')
    await wrapper.setProps({ active: false })
    await wrapper.setProps({ selected: { ...selected, id: 'node-2', documentId: 'document-2', fileName: 'SECOND.SLDPRT' } })
    expect(wrapper.emitted('preview')).toHaveLength(1)

    await wrapper.setProps({ active: true })
    expect(wrapper.emitted('preview')?.[1]?.[0]).toMatchObject({ documentId: 'document-2' })
    wrapper.unmount()
  })

  it('图档属性在顶栏常驻并允许折行，审批与批注工具在第二行', () => {
    const wrapper = mount(PreviewWorkspace, {
      props: { selected, related: [], bomItem },
    })

    const toolbar = wrapper.get('.pdm-preview-toolbar')
    const bar = toolbar.get('.pdm-preview-properties-bar')
    expect(bar.find('.pdm-preview-properties').exists()).toBe(true)
    expect(toolbar.element.firstElementChild).toBe(bar.element)
    expect(wrapper.find('.pdm-preview-document-switcher').exists()).toBe(false)
    expect(wrapper.find('.pdm-related-documents').exists()).toBe(false)
    expect(wrapper.find('.pdm-preview-markup-row #drawing-review-decision-host').exists()).toBe(true)
    expect(wrapper.find('.pdm-preview-markup-row [aria-label="图形批注工具"]').exists()).toBe(true)
    expect(wrapper.find('.pdm-preview-markup-row button[aria-label="保存批注"]').exists()).toBe(true)

    wrapper.unmount()
  })
  it('原图审核发送冻结版本且隔离错误预览状态',async()=>{const w=mount(PreviewWorkspace,{props:{selected,related:[],nativeOnlyReview:true,inlineReviewPanel:true,desktopAvailable:true,reviewVersionId:'frozen-id',reviewRevision:'W1',reviewPanelCollapsed:false},slots:{default:'<aside class="drawing-review-panel">审核边栏</aside>'}});expect(w.get('.pdm-preview-content').classes()).toContain('is-release-review');expect(w.find('iframe').exists()).toBe(false);await w.findAll('button').find(b=>b.text()==='加载交互预览')!.trigger('click');expect(w.emitted('preview')?.at(-1)).toEqual([selected,'frozen-id','W1']);window.dispatchEvent(new CustomEvent('pdm-preview-status',{detail:{state:'ready',documentId:'wrong',versionId:'frozen-id'}}));await nextTick();expect(w.emitted('previewReady')?.at(-1)?.[0]).toMatchObject({ready:false});window.dispatchEvent(new CustomEvent('pdm-preview-status',{detail:{state:'ready',fileName:selected.fileName}}));await nextTick();expect(w.emitted('previewReady')?.at(-1)?.[0]).toMatchObject({documentId:selected.documentId,versionId:'frozen-id',ready:true});await w.setProps({reviewVersionId:'different-id'});expect(w.emitted('previewReady')?.at(-1)?.[0]).toMatchObject({ready:false});w.unmount()});
  it('浏览器原图审核不回退PDF',()=>{const w=mount(PreviewWorkspace,{props:{selected,related:[],nativeOnlyReview:true,inlineReviewPanel:true,desktopAvailable:false}});expect(w.text()).toContain('Windows 客户端使用 eDrawings');expect(w.find('iframe').exists()).toBe(false);w.unmount()});

})
