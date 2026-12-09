import { afterAll, afterEach, beforeAll, beforeEach, expect, it, vi } from 'vitest'
import { DOMWrapper, flushPromises, mount } from '@vue/test-utils'
import ProjectGallery from '../src/components/ProjectGallery.vue'
import { batchProjectGallery, deleteProjectFile, listProjectFiles, listProjectGallery, PdmApiError, ProjectFileUploadReceiptUnknownError,
  renameProjectFile, uploadProjectFile } from '../src/api'
import type { ProjectGalleryItem, ProjectGalleryPage } from '../src/types'

const dialogs = vi.hoisted(() => ({ confirm: vi.fn() }))
vi.mock('../src/api', async importOriginal => ({
  ...await importOriginal<typeof import('../src/api')>(),
  listProjectGallery: vi.fn(), batchProjectGallery: vi.fn(),
  listProjectFiles: vi.fn(), uploadProjectFile: vi.fn(), renameProjectFile: vi.fn(), deleteProjectFile: vi.fn(),
}))
vi.mock('element-plus', () => ({ ElMessageBox: dialogs }))
vi.mock('../src/statusMessage', () => ({ ElMessage: { success: vi.fn(), error: vi.fn() } }))
vi.mock('@lucide/vue', () => {
  const icon = { render: () => null }
  return { ChevronLeft: icon, ChevronRight: icon, Film: icon, Image: icon, Maximize2: icon, Pause: icon, Pencil: icon, Pin: icon, PinOff: icon, Play: icon,
    RotateCcw: icon, RotateCw: icon, Trash2: icon, X: icon, ZoomIn: icon, ZoomOut: icon }
})

const photo: ProjectGalleryItem = {
  id: 'photo', versionId: 'v1', fileName: '装配照片.jpg', description: '主机装配', kind: 'image',
  contentType: 'image/jpeg', fileLength: 650000, uploadedAt: '2026-12-04T10:00:00Z', folderPath: '照片视频 / 装配',
}
const video: ProjectGalleryItem = {
  ...photo, id: 'video', versionId: 'v2', fileName: '设备试运转.mp4', description: '出厂试运转', kind: 'video', contentType: 'video/mp4',
}
const page = (items: ProjectGalleryItem[], overrides: Partial<ProjectGalleryPage> = {}): ProjectGalleryPage => ({
  folderId: 'media-folder', folderName: '照片视频', items, page: 1, pageSize: 24, total: items.length, ...overrides,
})
const mockList = vi.mocked(listProjectGallery)
const mockBatch = vi.mocked(batchProjectGallery)
const mockFiles = vi.mocked(listProjectFiles)
const mockUpload = vi.mocked(uploadProjectFile)
const mockRename = vi.mocked(renameProjectFile)
const mockDelete = vi.mocked(deleteProjectFile)
const projectFile = { id: 'stored-file', fileName: photo.fileName, folderId: 'media-folder', rootProjectId: 'p1',
  createdBy: 'engineer', updatedBy: 'engineer', createdAt: photo.uploadedAt, updatedAt: photo.uploadedAt }
const srcPath = (source?: string) => new URL(source ?? '', 'http://gallery.test').pathname
let wrapper: ReturnType<typeof mount<typeof ProjectGallery>> | undefined
const savedShowModal = Object.getOwnPropertyDescriptor(HTMLDialogElement.prototype, 'showModal')
const savedClose = Object.getOwnPropertyDescriptor(HTMLDialogElement.prototype, 'close')

beforeAll(() => {
  Object.defineProperties(HTMLDialogElement.prototype, {
    showModal: { configurable: true, value(this: HTMLDialogElement) { this.setAttribute('open', '') } },
    close: { configurable: true, value(this: HTMLDialogElement) { this.removeAttribute('open') } },
  })
})
afterAll(() => {
  if (savedShowModal) Object.defineProperty(HTMLDialogElement.prototype, 'showModal', savedShowModal)
  else Reflect.deleteProperty(HTMLDialogElement.prototype, 'showModal')
  if (savedClose) Object.defineProperty(HTMLDialogElement.prototype, 'close', savedClose)
  else Reflect.deleteProperty(HTMLDialogElement.prototype, 'close')
})
beforeEach(() => {
  mockList.mockReset().mockResolvedValue(page([photo, video]))
  mockBatch.mockReset().mockResolvedValue({ matched: 1, changed: 1, skipped: 0 })
  mockFiles.mockReset().mockResolvedValue([])
  mockUpload.mockReset().mockResolvedValue(projectFile)
  mockRename.mockReset().mockResolvedValue(projectFile)
  mockDelete.mockReset().mockResolvedValue(projectFile)
  dialogs.confirm.mockReset().mockResolvedValue('confirm')
  const paused = new WeakMap<HTMLMediaElement, boolean>()
  vi.spyOn(HTMLMediaElement.prototype, 'paused', 'get').mockImplementation(function (this: HTMLMediaElement) {
    return paused.get(this) ?? true
  })
  vi.spyOn(HTMLMediaElement.prototype, 'play').mockImplementation(function (this: HTMLMediaElement) {
    paused.set(this, false)
    this.dispatchEvent(new Event('play'))
    this.dispatchEvent(new Event('playing'))
    return Promise.resolve()
  })
  vi.spyOn(HTMLMediaElement.prototype, 'pause').mockImplementation(function (this: HTMLMediaElement) {
    if (this.paused) return
    paused.set(this, true)
    this.dispatchEvent(new Event('pause'))
  })
  vi.spyOn(HTMLMediaElement.prototype, 'load').mockImplementation(() => {})
})
afterEach(() => { wrapper?.unmount(); wrapper = undefined; vi.restoreAllMocks() })

function render(props: { projectId?: string; token?: string; canOpenFolder?: boolean } = {}) {
  wrapper = mount(ProjectGallery, { attachTo: document.body, props: { projectId: 'p1', token: 'secret-token', ...props } })
  return wrapper
}

function previewDialog() {
  const node = document.body.querySelector<HTMLDialogElement>('dialog[aria-label="媒体预览"]')
  expect(node).not.toBeNull()
  return new DOMWrapper(node!)
}

it('requests only cover URLs in the gallery and emits the authorized folder ID', async () => {
  const view = render()
  await flushPromises()
  expect(mockList).toHaveBeenCalledWith('p1', 1, 24, undefined, 'secret-token', expect.any(AbortSignal))
  expect(view.findAll('img').map(image => srcPath(image.attributes('src')))).toEqual([
    '/api/projects/p1/gallery/photo/v1/thumbnail', '/api/projects/p1/gallery/video/v2/thumbnail',
  ])
  expect(view.find('video').exists()).toBe(false)
  expect(view.text()).not.toContain('打开文件夹')
  await view.setProps({ canOpenFolder: true })
  await view.findAll('button').find(button => button.text() === '打开文件夹')!.trigger('click')
  expect(view.emitted('open-folder')).toEqual([['media-folder']])
  await view.get('img[src$="/photo/v1/thumbnail"]').trigger('error')
  expect(view.find('img[src$="/photo/v1/thumbnail"]').exists()).toBe(false)
  expect(view.find('[aria-label="预览图片 装配照片.jpg"]').exists()).toBe(true)
})

it('zooms a photo, opens a native video only on demand and restores gallery focus and scroll', async () => {
  const view = render()
  await flushPromises()
  const card = view.get('[aria-label="预览图片 装配照片.jpg"]')
  const scroller = view.get<HTMLElement>('.project-gallery__scroller').element
  scroller.scrollTop = 140
  await card.trigger('click')
  const dialog = previewDialog()
  expect(dialog.attributes()).toHaveProperty('open')
  expect(srcPath(dialog.get('img').attributes('src'))).toBe('/api/projects/p1/gallery/photo/v1/media')
  await dialog.get('img').trigger('load')
  await dialog.get('[aria-label="放大图片"]').trigger('click')
  expect(dialog.get('[aria-label="恢复原比例"]').text()).toBe('150%')
  expect(dialog.get('.project-gallery-preview__surface').attributes('style')).toContain('width: 150%')
  await dialog.trigger('keydown', { key: 'ArrowRight' })
  const player = dialog.get('video')
  expect(srcPath(player.attributes('src'))).toBe('/api/projects/p1/gallery/video/v2/media')
  expect(player.attributes('preload')).toBe('metadata')
  expect(player.attributes()).toHaveProperty('controls')
  await player.trigger('keydown', { key: 'ArrowLeft' })
  expect(dialog.find('video').exists()).toBe(true)
  Object.defineProperty(player.element, 'duration', { value: 85.4 })
  await player.trigger('loadedmetadata')
  scroller.scrollTop = 0
  await dialog.trigger('cancel')
  await flushPromises()
  expect(document.body.querySelector('dialog[aria-label="媒体预览"]')).toBeNull()
  expect(scroller.scrollTop).toBe(140)
  expect(document.activeElement).toBe(card.element)
  expect(view.get('.project-gallery__duration').text()).toBe('1:25')
})

it('plays one video directly on its card and stops it when enlarging or changing filters', async () => {
  const secondVideo = { ...video, id: 'video-2', fileName: '设备试运转 2.mp4' }
  mockList.mockResolvedValueOnce(page([video, secondVideo])).mockResolvedValueOnce(page([photo]))
  const view = render()
  await flushPromises()
  expect(view.find('video').exists()).toBe(false)
  const playButton = view.get<HTMLButtonElement>('[aria-label="播放视频 设备试运转.mp4"]')
  playButton.element.focus()
  await playButton.trigger('click')
  await flushPromises()
  const first = view.get('video').element
  expect(srcPath(first.getAttribute('src')!)).toBe('/api/projects/p1/gallery/video/v2/media')
  expect(document.activeElement).toBe(view.get('[aria-label="暂停视频 设备试运转.mp4"]').element)
  expect(HTMLMediaElement.prototype.play).toHaveBeenCalledTimes(1)
  expect(document.body.querySelector('dialog')).toBeNull()
  await view.get('[aria-label="播放视频 设备试运转 2.mp4"]').trigger('click')
  await flushPromises()
  expect(first.getAttribute('src')).toBeNull()
  expect(HTMLMediaElement.prototype.pause).toHaveBeenCalledTimes(1)
  expect(HTMLMediaElement.prototype.load).toHaveBeenCalledTimes(1)
  expect(view.findAll('video')).toHaveLength(1)
  expect(view.get('video').attributes('aria-label')).toBe('卡片视频 设备试运转 2.mp4')
  await view.get('[aria-label="放大视频 设备试运转 2.mp4"]').trigger('click')
  await flushPromises()
  expect(view.find('video').exists()).toBe(false)
  const dialog = previewDialog()
  expect(dialog.get('video').attributes('aria-label')).toBe('设备试运转 2.mp4')
  await dialog.get('[aria-label="关闭预览"]').trigger('click')
  expect(document.activeElement?.getAttribute('aria-label')).toBe('预览视频 设备试运转 2.mp4')
  await view.get('[aria-label="播放视频 设备试运转.mp4"]').trigger('click')
  await view.findAll('button').find(button => button.text() === '图片')!.trigger('click')
  await flushPromises()
  expect(view.find('video').exists()).toBe(false)
  expect(HTMLMediaElement.prototype.pause).toHaveBeenCalledTimes(3)
})

it('pauses and resumes the same inline player without reloading the media or discarding its position', async () => {
  const view = render()
  await flushPromises()
  const play = '[aria-label="播放视频 设备试运转.mp4"]'
  const pause = '[aria-label="暂停视频 设备试运转.mp4"]'
  await view.get(play).trigger('click')
  await flushPromises()
  const first = view.get('video').element
  const source = first.getAttribute('src')
  expect(view.get(pause).classes()).toContain('is-playing')
  first.currentTime = 23.5
  await view.get(pause).trigger('click')
  expect(first.paused).toBe(true)
  expect(first.currentTime).toBe(23.5)
  expect(view.get(play).classes()).not.toContain('is-playing')
  await view.get(play).trigger('click')
  await flushPromises()
  expect(first.paused).toBe(false)
  expect(first.currentTime).toBe(23.5)
  expect(view.get('video').element).toBe(first)
  expect(first.getAttribute('src')).toBe(source)
  expect(view.get(pause).classes()).toContain('is-playing')
  expect(HTMLMediaElement.prototype.play).toHaveBeenCalledTimes(2)
  expect(HTMLMediaElement.prototype.pause).toHaveBeenCalledTimes(1)
  expect(HTMLMediaElement.prototype.load).not.toHaveBeenCalled()
  expect(mockList).toHaveBeenCalledTimes(1)
  first.pause()
  await flushPromises()
  expect(view.get(play).classes()).not.toContain('is-playing')
})

it('fetches another page only at a preview boundary and keeps the browsing page in place', async () => {
  mockList.mockResolvedValueOnce(page([photo], { pageSize: 1, total: 2 }))
    .mockResolvedValueOnce(page([video], { page: 2, pageSize: 1, total: 2 }))
  const view = render()
  await flushPromises()
  await view.get('[aria-label="预览图片 装配照片.jpg"]').trigger('click')
  expect(mockList).toHaveBeenCalledTimes(1)
  const dialog = previewDialog()
  await dialog.get('[aria-label="下一项"]').trigger('click')
  await flushPromises()
  expect(mockList).toHaveBeenLastCalledWith('p1', 2, 24, undefined, 'secret-token', expect.any(AbortSignal))
  expect(dialog.find('video').exists()).toBe(true)
  await dialog.get('[aria-label="关闭预览"]').trigger('click')
  expect(view.find('[aria-label="预览图片 装配照片.jpg"]').exists()).toBe(true)
  expect(view.find('[aria-label="预览视频 设备试运转.mp4"]').exists()).toBe(false)
})

it('aborts stale filters and clears previous media when switching to a forbidden project', async () => {
  let completeOld!: (result: ProjectGalleryPage) => void
  mockList.mockImplementationOnce(() => new Promise(resolve => { completeOld = resolve }))
    .mockResolvedValueOnce(page([video]))
    .mockRejectedValueOnce(new PdmApiError('Forbidden', 403))
  const view = render({ canOpenFolder: true })
  await view.findAll('button').find(button => button.text() === '视频')!.trigger('click')
  await flushPromises()
  expect(mockList.mock.calls[0]![5]?.aborted).toBe(true)
  expect(mockList).toHaveBeenLastCalledWith('p1', 1, 24, 'video', 'secret-token', expect.any(AbortSignal))
  completeOld(page([photo]))
  await flushPromises()
  expect(view.text()).toContain(video.fileName)
  expect(view.text()).not.toContain(photo.fileName)
  await view.setProps({ projectId: 'forbidden' })
  await flushPromises()
  expect(view.text()).toContain('当前账号没有此项目图库的查看权限')
  expect(view.text()).not.toContain(video.fileName)
  expect(view.text()).not.toContain('打开文件夹')
})

it('refreshes an expired media authorization before requesting an original', async () => {
  let completeRenewal!: (result: ProjectGalleryPage) => void
  mockList.mockResolvedValueOnce(page([photo], { mediaExpiresAt: '2000-01-01T00:00:00Z' }))
    .mockImplementationOnce(() => new Promise(resolve => { completeRenewal = resolve }))
  const view = render()
  await flushPromises()
  await view.get('[aria-label="预览图片 装配照片.jpg"]').trigger('click')
  const dialog = previewDialog()
  expect(dialog.find('img').exists()).toBe(false)
  completeRenewal(page([photo], { mediaExpiresAt: '2099-12-04T10:00:00Z' }))
  await flushPromises()
  expect(srcPath(dialog.get('img').attributes('src'))).toBe('/api/projects/p1/gallery/photo/v1/media')
})

it('rechecks authorization after a permission change and never requests known unavailable covers', async () => {
  mockList.mockResolvedValueOnce(page([photo, { ...video, hasThumbnail: false }]))
    .mockRejectedValueOnce(new PdmApiError('Forbidden', 403))
  const view = render()
  await flushPromises()
  expect(view.findAll('img')).toHaveLength(1)
  await view.get('[aria-label="预览图片 装配照片.jpg"]').trigger('click')
  expect(previewDialog().attributes()).toHaveProperty('open')
  window.dispatchEvent(new Event('pdm-authorization-changed'))
  await flushPromises()
  expect(document.body.querySelector('dialog[aria-label="媒体预览"]')).toBeNull()
  expect(view.text()).toContain('当前账号没有此项目图库的查看权限')
  expect(view.text()).not.toContain(photo.fileName)
  expect(mockList).toHaveBeenCalledTimes(2)
})

it('keeps a visible empty folder uploadable, validates formats and retries only failed files', async () => {
  const uploadable = page([], { canUpload: true, acceptedUploadExtensions: ['.jpg'], maxUploadBytes: 200 })
  mockList.mockResolvedValue(uploadable)
  mockFiles.mockResolvedValue([projectFile])
  mockUpload.mockRejectedValueOnce(new Error('分块上传失败，请重试。'))
  const view = render()
  await flushPromises()
  expect(view.text()).toContain('暂无图片或视频')
  const input = view.get<HTMLInputElement>('input[type="file"]')
  expect(input.attributes('accept')).toBe('.jpg')
  Object.defineProperty(input.element, 'files', { value: [new File(['1'], photo.fileName), new File(['2'], '第二张.JPG'), new File(['3'], '不支持.zip')] })
  await input.trigger('change')
  await flushPromises()
  expect(mockFiles).toHaveBeenCalledTimes(1)
  expect(mockUpload.mock.calls.map(call => call[2].name)).toEqual([expect.stringMatching(/^装配照片_\d{8}-\d{6}\.jpg$/), '第二张.JPG'])
  expect(mockUpload.mock.calls.every(call => call[0] === 'p1' && call[1] === 'media-folder')).toBe(true)
  expect(view.text()).toContain('此文件格式不支持在图库中上传')
  expect(view.text()).toContain('分块上传失败')
  await view.findAll('button').find(button => button.text() === '重试上传')!.trigger('click')
  await flushPromises()
  expect(mockUpload.mock.calls[2]?.[2].name).toBe(mockUpload.mock.calls[0]?.[2].name)
  expect(mockUpload).toHaveBeenCalledTimes(3)
  expect(mockList).toHaveBeenCalledTimes(3)
})

it('reloads after an unknown upload receipt and requires checking the file list before reupload', async () => {
  mockList.mockResolvedValue(page([], { canUpload: true, acceptedUploadExtensions: ['.jpg'] }))
  mockUpload.mockRejectedValueOnce(new ProjectFileUploadReceiptUnknownError())
  const view = render()
  await flushPromises()
  const input = view.get<HTMLInputElement>('input[type="file"]')
  Object.defineProperty(input.element, 'files', { value: [new File(['1'], '待核对.jpg')] })
  await input.trigger('change')
  await flushPromises()
  expect(view.text()).toContain('暂未收到项目文件提交结果')
  expect(view.text()).not.toContain('重试上传')
  expect(mockUpload).toHaveBeenCalledTimes(1)
  expect(mockList).toHaveBeenCalledTimes(2)
})

it('honors per-file permissions and synchronizes the named or recycled file from preview', async () => {
  const editable = { ...photo, canRename: true, canDelete: true }
  const next = { ...photo, id: 'another', fileName: '下一张.jpg' }
  mockList.mockResolvedValueOnce(page([editable, video])).mockResolvedValueOnce(page([editable]))
    .mockResolvedValueOnce(page([{ ...editable, fileName: '现场照片.jpg' }, next])).mockResolvedValueOnce(page([next]))
  mockRename.mockResolvedValue({ ...projectFile, fileName: '现场照片.jpg' })
  dialogs.confirm.mockImplementationOnce(async message => {
    expect(message({ cancel: vi.fn() }).children).toContain('移入回收站')
    return 'confirm'
  })
  const view = render()
  await flushPromises()
  expect(view.find('[aria-label^="删除 "]').exists()).toBe(false)
  expect(view.find('[aria-label^="重命名 "]').exists()).toBe(false)
  await view.get('[aria-label="预览视频 设备试运转.mp4"]').trigger('click')
  expect(previewDialog().find('[aria-label="媒体操作"]').exists()).toBe(false)
  await previewDialog().get('[aria-label="关闭预览"]').trigger('click')
  await view.findAll('button').find(button => button.text() === '图片')!.trigger('click')
  await flushPromises()
  await view.get('[aria-label="预览图片 装配照片.jpg"]').trigger('click')
  const dialog = previewDialog()
  await dialog.get('h2 button').trigger('click')
  const name = dialog.get<HTMLInputElement>('[aria-label="文件名称"]')
  await name.setValue('现场照片.jpg')
  await name.trigger('keydown', { key: 'Enter' })
  await flushPromises()
  expect(mockRename).toHaveBeenCalledWith('p1', 'photo', '现场照片.jpg', 'secret-token')
  expect(dialog.get('h2').text()).toBe('现场照片.jpg')
  expect(view.find('[aria-label="预览图片 现场照片.jpg"]').exists()).toBe(true)
  await dialog.get('[aria-label="删除 现场照片.jpg"]').trigger('click')
  await flushPromises()
  expect(dialogs.confirm).toHaveBeenCalledWith(expect.any(Function), '删除文件', expect.objectContaining({ appendTo: dialog.element }))
  expect(mockDelete).toHaveBeenCalledWith('p1', 'photo', 'secret-token')
  expect(mockList.mock.calls.slice(1).map(call => call[3])).toEqual(['image', 'image', 'image'])
  expect(dialog.get('h2').text()).toBe('下一张.jpg')
  await dialog.get('[aria-label="关闭预览"]').trigger('click')
  expect(view.find('[aria-label="预览图片 现场照片.jpg"]').exists()).toBe(false)
  expect(document.activeElement?.getAttribute('aria-label')).toBe('预览图片 下一张.jpg')
  expect(view.get('[aria-pressed="true"]').text()).toBe('图片')
})

it('saves a card rename on blur and preserves a rejected draft without stealing focus', async () => {
  const editable = { ...photo, canRename: true, canDelete: true }
  const renamed = { ...editable, fileName: '修改后的名称.jpg' }
  mockList.mockResolvedValueOnce(page([editable, video])).mockResolvedValueOnce(page([renamed, video]))
  mockRename.mockRejectedValueOnce(new Error('文件夹内存在同名文件。')).mockResolvedValueOnce({ ...projectFile, fileName: renamed.fileName })
  const view = render()
  await flushPromises()
  await view.get<HTMLInputElement>('[aria-label="选择 装配照片.jpg"]').setValue(true)
  await view.get('.gallery-inline-name__button').trigger('click')
  const name = view.get<HTMLInputElement>('[aria-label="文件名称"]')
  await name.setValue(renamed.fileName)
  const outside = view.get<HTMLElement>('.project-gallery__scroller').element
  outside.tabIndex = -1
  outside.focus()
  await flushPromises()
  expect(view.get('[role="alert"]').text()).toContain('文件夹内存在同名文件')
  expect(name.element.value).toBe(renamed.fileName)
  expect(document.activeElement).toBe(outside)
  expect(mockList).toHaveBeenCalledTimes(1)
  name.element.focus()
  await name.trigger('keydown', { key: 'Enter' })
  await flushPromises()
  expect(document.body.querySelector('dialog')).toBeNull()
  expect(view.get('.gallery-inline-name__button').text()).toBe(renamed.fileName)
  expect(view.get<HTMLInputElement>('[aria-label="选择 修改后的名称.jpg"]').element.checked).toBe(true)
  expect(mockList).toHaveBeenCalledTimes(2)
})

it('stops card playback and dismisses a pending file operation when current-project permissions change', async () => {
  const editable = { ...photo, canRename: true, canDelete: true }
  mockList.mockResolvedValueOnce(page([editable, video]))
    .mockResolvedValueOnce(page([editable, video])).mockResolvedValueOnce(page([photo, video]))
  const cancelEdit = vi.fn()
  dialogs.confirm.mockImplementationOnce(message => new Promise((_, reject) => {
    message({ cancel: () => { cancelEdit(); reject('cancel') } })
  }))
  const view = render()
  await flushPromises()
  await view.get('[aria-label="播放视频 设备试运转.mp4"]').trigger('click')
  await flushPromises()
  const player = view.get('video').element
  window.dispatchEvent(new Event('pdm-authorization-changed'))
  await flushPromises()
  expect(player.getAttribute('src')).toBeNull()
  expect(view.find('video').exists()).toBe(false)
  expect(HTMLMediaElement.prototype.pause).toHaveBeenCalledTimes(1)

  await view.get('[aria-label="预览图片 装配照片.jpg"]').trigger('click')
  await previewDialog().get('[aria-label="删除 装配照片.jpg"]').trigger('click')
  window.dispatchEvent(new Event('pdm-authorization-changed'))
  await flushPromises()
  expect(cancelEdit).toHaveBeenCalledOnce()
  expect(document.body.querySelector('dialog[aria-label="媒体预览"]')).toBeNull()
  expect(mockDelete).not.toHaveBeenCalled()
  await view.get('[aria-label="预览图片 装配照片.jpg"]').trigger('click')
  expect(previewDialog().find('[aria-label="媒体操作"]').exists()).toBe(false)
  expect(mockList).toHaveBeenCalledTimes(3)
})

it('applies a pin and removes it in preview while updating list order and badges', async () => {
  const pinnable = { ...photo, canPin: true }
  mockList.mockResolvedValueOnce(page([video, pinnable], { canPin: true }))
    .mockResolvedValueOnce(page([{ ...pinnable, isPinned: true }, video], { canPin: true }))
    .mockResolvedValueOnce(page([video, pinnable], { canPin: true }))
  const view = render()
  await flushPromises()
  await view.get('[aria-label="预览图片 装配照片.jpg"]').trigger('click')
  const dialog = previewDialog()
  await dialog.get('[aria-label="置顶 装配照片.jpg"]').trigger('click')
  await flushPromises()
  expect(mockBatch).toHaveBeenCalledWith('p1', 'pin', { fileIds: ['photo'], operationId: expect.any(String) }, 'secret-token')
  expect(view.findAll('.project-gallery__item')[0]!.text()).toContain('置顶')
  await dialog.get('[aria-label="取消置顶 装配照片.jpg"]').trigger('click')
  await flushPromises()
  expect(mockBatch).toHaveBeenLastCalledWith('p1', 'unpin', { fileIds: ['photo'], operationId: expect.any(String) }, 'secret-token')
  expect(view.find('.project-gallery__pin').exists()).toBe(false)
  expect(dialog.get('h2').text()).toBe(photo.fileName)
  expect(mockList).toHaveBeenCalledTimes(3)
})

it('preserves manual checks across pages, inverts the visible page, and applies only eligible IDs', async () => {
  const readable = { ...photo, id: 'read-only', fileName: '只可查看.jpg' }
  const pinnable = { ...photo, canPin: true }
  const deletable = { ...video, canDelete: true, canRename: true }
  const capabilities = { canPin: true, canBatchRecycle: true, total: 3, pageSize: 2 }
  const otherPage = page([deletable], { ...capabilities, page: 2 })
  mockList.mockResolvedValueOnce(page([pinnable, readable], capabilities)).mockResolvedValue(otherPage)
  let finishBatch!: (result: { matched: number; changed: number; skipped: number }) => void
  mockBatch.mockImplementationOnce(() => new Promise(resolve => { finishBatch = resolve }))
  const view = render()
  await flushPromises()
  expect(view.findAll('button').some(button => /^(多选|退出多选)$/.test(button.text()))).toBe(false)
  expect(view.get<HTMLInputElement>('[aria-label="选择 装配照片.jpg"]').element.checked).toBe(false)
  await view.findAll('button').find(button => button.text() === '反选本页')!.trigger('click')
  expect(view.get<HTMLInputElement>('[aria-label="选择 装配照片.jpg"]').element.checked).toBe(true)
  expect(view.get<HTMLInputElement>('[aria-label="选择 只可查看.jpg"]').element.disabled).toBe(true)
  await view.get('[aria-label="下一页"]').trigger('click')
  await flushPromises()
  await view.get<HTMLInputElement>('[aria-label="选择 设备试运转.mp4"]').setValue(true)
  expect(view.text()).toContain('已选 2 项')
  await view.findAll('button').find(button => button.text() === '批量置顶')!.trigger('click')
  expect(view.get<HTMLButtonElement>('.gallery-inline-name__button').element.disabled).toBe(true)
  finishBatch({ matched: 1, changed: 1, skipped: 0 })
  await flushPromises()
  expect(mockBatch).toHaveBeenCalledWith('p1', 'pin', { fileIds: ['photo'], operationId: expect.any(String) }, 'secret-token', expect.any(AbortSignal))
  expect(view.text()).toContain('已置顶 1 项')
  expect(view.text()).toContain('已选 0 项')
  expect(view.get<HTMLButtonElement>('.gallery-inline-name__button').element.disabled).toBe(false)
  expect(mockList).toHaveBeenCalledTimes(3)
})

it('freezes cross-page selection, excludes denied and new files, and retains selection on cancellation or failure', async () => {
  const asOf = '2026-12-04T12:00:00Z'
  const capabilities = { canPin: true, canBatchRecycle: true, total: 4, pageSize: 2, selectionAsOf: asOf }
  const oldItem = { ...photo, id: 'old-item', fileName: '跨页照片.jpg', canDelete: true }
  const newItem = { ...photo, id: 'just-uploaded', fileName: '刚上传.jpg', canDelete: true, uploadedAt: '2026-12-04T13:00:00Z' }
  const nextPage = page([oldItem, newItem], { ...capabilities, page: 2, total: 5, selectionAsOf: '2026-12-04T14:00:00Z' })
  mockList.mockResolvedValueOnce(page([{ ...photo, canDelete: true }, video], capabilities)).mockResolvedValue(nextPage)
  dialogs.confirm.mockRejectedValueOnce('cancel')
  mockBatch.mockRejectedValueOnce(new Error('网络异常，请重试。')).mockResolvedValueOnce({ matched: 1, changed: 1, skipped: 1 })
  const view = render()
  await flushPromises()
  const button = (text: string) => view.findAll('button').find(candidate => candidate.text() === text)!
  await button('全选').trigger('click')
  expect(mockList).toHaveBeenCalledTimes(1)
  expect(view.get<HTMLInputElement>('[aria-label="选择 装配照片.jpg"]').element.checked).toBe(true)
  expect(view.get<HTMLInputElement>('[aria-label="选择 设备试运转.mp4"]').element.checked).toBe(false)
  await view.get('[aria-label="下一页"]').trigger('click')
  await flushPromises()
  expect(view.get<HTMLInputElement>('[aria-label="选择 刚上传.jpg"]').element.disabled).toBe(true)
  await view.get<HTMLInputElement>('[aria-label="选择 跨页照片.jpg"]').setValue(false)
  expect(view.text()).toContain('已选当前筛选结果 3 项')
  await button('批量移入回收站').trigger('click')
  await flushPromises()
  expect(mockBatch).not.toHaveBeenCalled()
  await button('批量移入回收站').trigger('click')
  await flushPromises()
  expect(view.text()).toContain('网络异常，请重试。')
  await button('批量移入回收站').trigger('click')
  await flushPromises()
  const [first, retry] = mockBatch.mock.calls.map(call => call[2])
  expect(first).toEqual({ allMatching: true, selectionAsOf: asOf, kind: undefined, excludedIds: ['old-item'], operationId: expect.any(String) })
  expect(retry).toEqual(first)
  expect(view.text()).toContain('另有 1 项未执行')
  await button('图片').trigger('click')
  await flushPromises()
  expect(view.text()).toContain('已选 0 项')
})
