import { ref, shallowReactive } from 'vue'
import { postDesktopMessage } from './api'
import type { WorkspaceLocalFileState } from './types'

// 客户端设计树缩略图：复用客户端“本地轻量预览”的本地只读缓存缩略图（浏览器端没有本地缓存，保持原图标）。
const thumbnails = shallowReactive(new Map<string, { key: string; url: string }>())
const requests = new Map<string, { desired?: string; pending?: string }>()
const context = ref(0)
let listening = false

export function resetDocumentThumbnails() {
  context.value++
  thumbnails.clear()
  for (const [id, request] of requests) {
    if (request.pending === undefined) requests.delete(id)
    else request.desired = undefined
  }
}

export function documentThumbnailKey(version: string, file?: WorkspaceLocalFileState) {
  return file?.localState === 'ReadOnlyCache'
    ? JSON.stringify([context.value, version, file.fullPath, file.localRevision, file.lastWriteTimeUtc])
    : JSON.stringify([context.value, version])
}

function send(id: string, request: { desired?: string; pending?: string }) {
  request.pending = request.desired
  postDesktopMessage('tree-thumbnail-request', { documentId: id })
}

function ensureListener() {
  if (listening || typeof window === 'undefined') return
  listening = true
  window.addEventListener('pdm-tree-thumbnail-status', event => {
    const detail = (event as CustomEvent<{ documentId?: string; dataUrl?: string }>).detail
    if (!detail?.documentId) return
    const id = detail.documentId
    const request = requests.get(id)
    if (!request || request.pending === undefined) return
    const key = request.pending
    request.pending = undefined
    if (request.desired === undefined) requests.delete(id)
    else if (request.desired !== key) send(id, request)
    else if (detail.dataUrl) thumbnails.set(id, { key, url: detail.dataUrl })
    else thumbnails.delete(id)
  })
}

export function requestDocumentThumbnail(documentId: string | undefined, key: string) {
  if (!documentId || typeof window === 'undefined' || !window.chrome?.webview) return
  ensureListener()
  const request = requests.get(documentId) ?? {}
  if (request.desired === key) return
  request.desired = key
  requests.set(documentId, request)
  if (request.pending === undefined) send(documentId, request)
}

export function documentThumbnail(documentId: string | undefined, key: string) {
  const image = documentId ? thumbnails.get(documentId) : undefined
  return image?.key === key ? image.url : undefined
}
