import type { BomItem, BomKind, DocumentNode } from './types'

function leafName(path: string) {
  return (path.replaceAll('\\', '/').split('/').pop() ?? '').trim().toLowerCase()
}

function modelName(path: string) {
  return leafName(path).replace(/\.(sldasm|sldprt|easm|eprt)$/i, '')
}

function componentPath(name: string) {
  return (name.split('@')[0] ?? '').replaceAll('\\', '/').toLowerCase()
    .split('/').map(segment => segment.split('~')[0]?.trim() ?? '').filter(Boolean).join('/')
}

export function findPreviewComponent(root: DocumentNode, name: string, configuration: string) {
  const path = componentPath(name)
  const occurrence = leafName(path)
  if (!occurrence) return undefined
  const componentName = modelName(occurrence)
  const fileStem = componentName.replace(/-\d+$/, '')
  const config = configuration.trim().toLowerCase()
  const pathMatches: DocumentNode[] = []
  const occurrenceMatches: DocumentNode[] = []
  const fileMatches: DocumentNode[] = []
  const visit = (node: DocumentNode, parentPath: string) => {
    const instance = leafName(node.instancePath ?? '')
    const nodePath = instance ? parentPath + '/' + instance : parentPath
    if (node.kind !== 'Drawing' && (!config || node.configuration.trim().toLowerCase() === config)) {
      if (instance === occurrence) {
        occurrenceMatches.push(node)
        if (parentPath && path.endsWith(nodePath)) pathMatches.push(node)
      }
      const candidate = modelName(node.fileName)
      if (candidate === componentName || candidate === fileStem) fileMatches.push(node)
    }
    node.children.forEach(child => visit(child, nodePath))
  }
  root.children.forEach(child => visit(child, ''))

  // 同一图档的多个实例可共享属性。不同图档或配置同名时保留未匹配状态。
  const matches = pathMatches.length ? pathMatches : occurrenceMatches.length ? occurrenceMatches : fileMatches
  const first = matches[0]
  return first?.documentId && matches.every(node =>
    node.documentId === first.documentId && node.configuration === first.configuration) ? first : undefined
}

export interface ComponentBomMatch {
  kind: BomKind
  item: BomItem & { id: string }
}

export function findComponentBomMatches(rows: ComponentBomMatch[], node: DocumentNode, occurrence: string, assemblyDocumentId: string) {
  const value = (text?: string) => text?.trim().toLowerCase() ?? ''
  const documentId = value(node.documentId)
  if (!documentId) return []
  const configuration = value(node.configuration)
  const activeRows = rows.filter(({ item }) => !item.manuallyExcluded && !item.deletedAt)
  const sameDocument = activeRows.filter(({ item }) => value(item.sourceDocumentId) === documentId)
  const compatible = sameDocument.filter(({ item }) => !value(item.sourceConfiguration)
    || value(item.sourceConfiguration) === configuration)
  const path = componentPath(occurrence)
  const root = value(assemblyDocumentId).replaceAll('-', '')
  const exact = compatible.filter(({ item }) => {
    const source = componentPath(item.sourceInstancePath ?? '')
    const scope = /^roots\/([^/]+)\//.exec(source)
    if (scope && scope[1] !== root) return false
    const relative = source.replace(/^roots\/[^/]+\//, '')
    return !!relative && (path === relative || path.endsWith('/' + relative))
  })
  const configured = compatible.filter(({ item }) => !!value(item.sourceConfiguration))
  if (sameDocument.length) return exact.length ? exact : configured.length ? configured : compatible

  // A drawing number can identify a manually maintained row without source metadata.
  const drawingNumber = value(node.drawingNumber)
  return drawingNumber ? activeRows.filter(({ item }) => !item.sourceDocumentId && !item.sourceConfiguration
    && value(item.drawingNumber) === drawingNumber) : []
}
