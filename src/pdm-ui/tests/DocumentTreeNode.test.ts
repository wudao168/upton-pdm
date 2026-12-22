import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import DocumentTreeNode from '../src/components/DocumentTreeNode.vue'
import type { DocumentNode } from '../src/types'
import { resetDocumentThumbnails } from '../src/documentThumbnails'

afterEach(() => vi.unstubAllGlobals())

const detailAttribute = 'data-document-tree-detail'

function node(id: string, name: string, children: DocumentNode[] = []): DocumentNode {
  return {
    id,
    documentId: id,
    drawingNumber: id,
    name,
    fileName: `${id}.SLDASM`,
    kind: 'Assembly',
    configuration: '默认',
    quantity: 1,
    version: 'W1',
    snapshotVersion: 'W1',
    status: 'Normal',
    children,
  }
}

describe('DocumentTreeNode', () => {
  it('当前图纸版本已发布时标绿，升档后从悬停说明查看上次发布版本', async () => {
    const root = { ...node('part', '零件'), drawingVersionNumber: 3, version: 'A', publishedVersion: 'A' }
    const wrapper = mount(DocumentTreeNode, { props: { node: root, selectedId: '' } })
    const version = () => wrapper.get('.pdm-tree-drawing-version')
    expect(version().text()).toBe('V3')
    expect(version().classes()).toContain('is-published')
    expect(wrapper.find('.pdm-tree-row__marker').exists()).toBe(false)
    await wrapper.setProps({ node: { ...root, drawingVersionNumber: 4, version: 'A-W1' } })
    expect(version().text()).toBe('V4')
    expect(version().classes()).not.toContain('is-published')
    expect(wrapper.get('.pdm-tree-row__content').attributes(detailAttribute)).toContain('发布版本 A；存档版本 A-W1（当前版本未发布）')
    expect(wrapper.find('.pdm-tree-row__marker').exists()).toBe(false)
  })
  it('优先显示结构待补全，悬停保留审核状态和引用版本说明', () => {
    const root: DocumentNode = { ...node('700022.00-01', '顶板-30'), drawingVersionNumber: 4, publishedVersion: 'A', snapshotVersion: 'W1', version: 'A-W1', versionAlignment: 'StructureStale', structureIndexPending: true }
    const wrapper = mount(DocumentTreeNode, { props: { node: root, selectedId: '', reviewStates: { [root.documentId!]: { label: '已批准', tone: 'success' } } } })
    const detail = wrapper.get('.pdm-tree-row__content').attributes(detailAttribute)
    expect(wrapper.get('.pdm-tree-row__icon .pdm-tree-row__marker.is-warning').text()).toBe('!')
    expect(detail).toContain('结构待补全')
    expect(detail).toContain('已批准')
    expect(wrapper.get('.pdm-tree-drawing-version').text()).toBe('V4')
    expect(detail).toContain('引用版本较旧')
  })
  it('红色异常优先于橙色提示，仍保留全部状态', () => {
    const root: DocumentNode = { ...node('part', '顶板'), structureIndexPending: true, versionAlignment: 'VersionConflict' }
    const wrapper = mount(DocumentTreeNode, { props: { node: root, selectedId: '' } })
    expect(wrapper.findAll('.pdm-tree-row__marker')).toHaveLength(1)
    expect(wrapper.get('.pdm-tree-row__icon .pdm-tree-row__marker.is-danger').text()).toBe('×')
    expect(wrapper.get('.pdm-tree-row__content').attributes(detailAttribute)).toMatch(/版本关系异常[\s\S]*结构待补全/)
  })
  it('嵌入组件显示随父装配存档，不显示缺失或未入库', () => {
    const embedded: DocumentNode = { ...node('embedded', '嵌入零件'), documentId: undefined, status: 'Virtual', version: '—', snapshotVersion: '—' }
    const wrapper = mount(DocumentTreeNode, { props: { node: embedded, selectedId: '' } })
    const detail = wrapper.get('.pdm-tree-row__content').attributes(detailAttribute)
    expect(detail).toContain('随父装配')
    expect(detail).toContain('嵌入存储')
    expect(detail).not.toContain('未入库')
    expect(wrapper.find('.pdm-tree-row__marker').exists()).toBe(false)
  })

  it('收到客户端本地轻量预览缩略图后在图标前显示小图，未返回时只显示原图标', async () => {
    vi.stubGlobal('chrome', { webview: { postMessage: vi.fn() } })
    const root = node('thumb-1', '切料机构')
    const wrapper = mount(DocumentTreeNode, { props: { node: root, selectedId: '' } })

    expect(wrapper.find('.pdm-tree-row__thumb').exists()).toBe(false)

    window.dispatchEvent(new CustomEvent('pdm-tree-thumbnail-status', {
      detail: { documentId: 'thumb-1', dataUrl: 'data:image/jpeg;base64,thumb' },
    }))
    await wrapper.vm.$nextTick()

    const thumb = wrapper.get('.pdm-tree-row__thumb')
    expect(thumb.attributes('src')).toBe('data:image/jpeg;base64,thumb')
    // 缩略图仍在 CAD 图标之前。
    expect(thumb.element.nextElementSibling?.querySelector('.pdm-cad-icon')).toBeTruthy()
  })

  it('initially expands only the root level and allows deeper levels to be opened manually', async () => {
    const grandchild = node('grandchild', '第二级')
    const child = node('child', '第一级', [grandchild])
    const root = node('root', '根节点', [child])
    const wrapper = mount(DocumentTreeNode, { props: { node: root, selectedId: '' } })

    const initialRows = wrapper.findAll('.pdm-tree-row')
    expect(initialRows.map(row => row.text())).toEqual(expect.arrayContaining([expect.stringContaining('根节点'), expect.stringContaining('第一级')]))
    expect(initialRows.some(row => row.text().includes('第二级'))).toBe(false)
    expect(initialRows[0].attributes('aria-expanded')).toBe('true')
    expect(initialRows[1].attributes('aria-expanded')).toBe('false')

    await initialRows[1].get('.pdm-tree-row__toggle').trigger('click')

    expect(wrapper.findAll('.pdm-tree-row').some(row => row.text().includes('第二级'))).toBe(true)
  })

  it('does not repeat the drawing number as a meaningless second line', () => {
    const wrapper = mount(DocumentTreeNode, { props: { node: node('R70000050.02-01', 'R70000050.02-01'), selectedId: '' } })

    expect(wrapper.find('.pdm-tree-row__label strong').text()).toBe('R70000050.02-01')
    expect(wrapper.find('.pdm-tree-row__label small').exists()).toBe(false)
  })
  it('未命中后随只读缓存到达重新取图，过期回包不显示，切换会话后清除旧图', async () => {
    const postMessage = vi.fn()
    vi.stubGlobal('chrome', { webview: { postMessage } })
    const root = node('late-cache', '新到缓存')
    const wrapper = mount(DocumentTreeNode, { props: { node: root, selectedId: '' } })
    const state = { documentId: 'late-cache', fileName: 'part.SLDPRT', fullPath: 'C:/QA/part.SLDPRT', localState: 'ReadOnlyCache' as const, localStateLabel: '只读缓存', localRevision: 'W1', latestRevision: 'W1', isReadOnly: true, message: '' }
    const reply = (dataUrl: string) => window.dispatchEvent(new CustomEvent('pdm-tree-thumbnail-status', { detail: { documentId: 'late-cache', dataUrl } }))
    reply('')
    await wrapper.setProps({ localStates: { 'late-cache': state } })
    expect(postMessage).toHaveBeenCalledTimes(2)
    await wrapper.setProps({ localStates: { 'late-cache': { ...state, localRevision: 'W2', lastWriteTimeUtc: '2026-12-03T00:00:00Z' } } })
    reply('data:image/png;base64,b2xk')
    await wrapper.vm.$nextTick()
    expect(wrapper.find('img.pdm-tree-row__thumb').exists()).toBe(false)
    expect(postMessage).toHaveBeenCalledTimes(3)
    reply('data:image/png;base64,bmV3')
    await wrapper.vm.$nextTick()
    expect(wrapper.get('img.pdm-tree-row__thumb').attributes('src')).toContain('bmV3')
    resetDocumentThumbnails()
    await wrapper.vm.$nextTick()
    expect(wrapper.find('img.pdm-tree-row__thumb').exists()).toBe(false)
    wrapper.unmount()
  })
})
