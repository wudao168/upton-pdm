import { flushPromises, mount } from '@vue/test-utils'
import ElementPlus, { ElMessageBox } from 'element-plus'
import { expect, it, vi } from 'vitest'
import BomFilesDialog from '../src/components/BomFilesDialog.vue'
const api = vi.hoisted(() => ({ readBomFiles: vi.fn(), readProcurementFiles: vi.fn(), readBomFileBlob: vi.fn(), readProcurementFileBlob: vi.fn(), adoptBomLibraryFiles: vi.fn(), removeBomFile: vi.fn(), uploadBomFile: vi.fn() }))
vi.mock('../src/api', () => api)
it('标准库物料依据服务端维护权限显示只读，既有附件仍可查看',async()=>{
  const file={id:'file',fileName:'已上传配图.jpg',kind:'Document',source:'项目上传',purpose:'配图'}
  api.readBomFiles.mockResolvedValue({files:[file],libraryUpdateAvailable:true,rowVersion:1,canEditFiles:false,isStandardLibraryMaterial:true})
  const wrapper=mount(BomFilesDialog,{attachTo:document.body,props:{token:'token',projectId:'project',row:{id:'standard',drawingNumber:'STD-001'},canEdit:true},global:{plugins:[ElementPlus]}})
  expect(document.querySelector('[aria-label="上传项目附件"]')).toBeNull()
  await flushPromises()
  expect(document.body.textContent).toContain('当前为只读')
  expect(document.querySelector('[aria-label="上传项目附件"]')).toBeNull()
  expect([...document.querySelectorAll('button')].some(button=>button.textContent==='移除')).toBe(false)
  expect([...document.querySelectorAll('button')].some(button=>button.textContent==='采用当前启用版本及资料')).toBe(false)
  expect(document.body.textContent).toContain('已上传配图.jpg')
  await wrapper.setProps({row:{id:'manager-row',drawingNumber:'STD-001'}})
  api.readBomFiles.mockResolvedValue({files:[file],libraryUpdateAvailable:true,rowVersion:1,canEditFiles:true,isStandardLibraryMaterial:true})
  await wrapper.setProps({row:{id:'authorized',drawingNumber:'STD-001'}});await flushPromises()
  expect(document.querySelector('[aria-label="上传项目附件"]')).not.toBeNull()
  expect([...document.querySelectorAll('button')].some(button=>button.textContent==='移除')).toBe(true)
  await wrapper.setProps({bomVersionId:'frozen-version'});await flushPromises()
  expect(document.querySelector('[aria-label="上传项目附件"]')).toBeNull()
  wrapper.unmount()
})
it('切换行和关闭后，旧附件请求不能回写到新行', async () => {
  let finishOld!: (value: any) => void
  api.readBomFiles.mockImplementation((_project: string, id: string) => id === 'old' ? new Promise(resolve => { finishOld = resolve }) : Promise.resolve({ files: [{ id: 'new-file', fileName: '新行图纸.pdf' }], libraryUpdateAvailable: false, rowVersion: 1 }))
  const wrapper = mount(BomFilesDialog, { props: { token: 'token', projectId: 'project', row: { id: 'old', drawingNumber: 'OLD' }, canEdit: false }, global: { plugins: [ElementPlus] } })
  await wrapper.setProps({ row: { id: 'new', drawingNumber: 'NEW' } }); await flushPromises()
  finishOld({ files: [], libraryUpdateAvailable: false, rowVersion: 1 }); await flushPromises()
  expect(wrapper.emitted('changed')).toHaveLength(1)
  expect((wrapper.emitted('changed')![0]![0] as any[])[0].id).toBe('new-file')
  wrapper.unmount()
})

it('确认采用时切换行，不向新行提交旧行的操作', async () => {
  let confirm!: () => void
  const dialog = vi.spyOn(ElMessageBox, 'confirm').mockImplementation(() => new Promise(resolve => {
    confirm = () => resolve('confirm' as Awaited<ReturnType<typeof ElMessageBox.confirm>>)
  }))
  const view = { files: [], rowVersion: 3, canEditFiles: true, libraryUpdateAvailable: true }
  api.readBomFiles.mockResolvedValue(view)
  api.adoptBomLibraryFiles.mockResolvedValue(view)
  const wrapper = mount(BomFilesDialog, {
    attachTo: document.body, props: { token: 'a', projectId: 'p', row: { id: 'old', drawingNumber: 'M1' }, canEdit: true },
    global: { plugins: [ElementPlus] },
  })
  try {
    await flushPromises()
    const adopt = [...document.querySelectorAll('button')].find(b => b.textContent?.trim() === '采用当前启用版本及资料')!
    adopt.click()
    await wrapper.setProps({ row: { id: 'new', drawingNumber: 'M2' } })
    await flushPromises()
    confirm()
    await flushPromises()
    expect(api.adoptBomLibraryFiles).not.toHaveBeenCalled()
  } finally { dialog.mockRestore(); wrapper.unmount() }
})

it('批量上传中切换项目，中止剩余文件且不回写旧附件', async () => {
  const view = { files: [], rowVersion: 1, canEditFiles: true }
  api.readBomFiles.mockResolvedValue(view)
  let finish!: () => void
  api.uploadBomFile.mockReset().mockImplementationOnce(() => new Promise(resolve => {
    finish = () => resolve({ ...view, files: [{ id: 'old', fileName: '旧项目.png' }] })
  })).mockResolvedValue(view)
  const wrapper = mount(BomFilesDialog, {
    attachTo: document.body, props: { token: 'a', projectId: 'p1', row: { id: 'item', drawingNumber: 'M1' }, canEdit: true },
    global: { plugins: [ElementPlus] },
  })
  try {
    await flushPromises()
    const input = document.querySelector('[aria-label="上传项目附件"]') as HTMLInputElement
    Object.defineProperty(input, 'files', { value: ['1.png', '2.png'].map(name => new File(['x'], name)) })
    input.dispatchEvent(new Event('change'))
    await wrapper.setProps({ projectId: 'p2' })
    await flushPromises()
    finish()
    await flushPromises()
    expect(api.uploadBomFile).toHaveBeenCalledTimes(1)
    expect(wrapper.emitted('changed')).toHaveLength(2)
  } finally { wrapper.unmount() }
})
