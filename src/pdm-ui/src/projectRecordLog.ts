import type { AuditEntry } from './types'

const managerNoteAction = 'project.manager-note'
const todoAction = 'project.todo.create'

export function projectRecordProjectId(entry: AuditEntry) {
  return entry.projectId ?? (entry.entityType === 'Project' ? entry.entityId : '')
}

export function todoRecordDetail(entry: AuditEntry) {
  const prefix = '创建待办并推送给 '
  if (!entry.detail.startsWith(prefix)) return { recipients: '—', dueDate: '未设置', content: entry.detail }
  const separator = entry.detail.indexOf('：', prefix.length)
  if (separator < 0) return { recipients: '—', dueDate: '未设置', content: entry.detail }
  const recipientAndDate = entry.detail.slice(prefix.length, separator)
  const dueDate = /；截止 (\d{4}-\d{2}-\d{2})$/.exec(recipientAndDate)
  return {
    recipients: (dueDate ? recipientAndDate.slice(0, dueDate.index) : recipientAndDate) || '—',
    dueDate: dueDate?.[1] ?? '未设置',
    content: entry.detail.slice(separator + 1) || '—',
  }
}

function recordIdentity(entry: AuditEntry) {
  const projectId = projectRecordProjectId(entry).toLowerCase()
  const actor = entry.actor.toLowerCase()
  return projectId && actor ? [projectId, actor] : undefined
}

function auditFraction(entry: AuditEntry) {
  return (entry.occurredAt.match(/\.(\d+)(?:Z|[+-]\d{2}:\d{2})$/i)?.[1] ?? '').padEnd(7, '0')
}

export function projectRecordLogRows(entries: readonly AuditEntry[]) {
  const notes = entries.filter(entry => entry.action === managerNoteAction)
  const todos = entries.filter(entry => entry.action === todoAction)
  if (!notes.length || !todos.length) return entries

  const notesById = new Map(notes.map(entry => [entry.id.toLowerCase(), entry]))
  const combined = new Set<string>()
  for (const todo of todos) {
    if (!todo.relatedProjectNoteId) continue
    const note = notesById.get(todo.relatedProjectNoteId.toLowerCase())
    const todoIdentity = recordIdentity(todo)
    const noteIdentity = note && recordIdentity(note)
    if (note && todoIdentity && noteIdentity?.every((value, index) => value === todoIdentity[index])) combined.add(note.id)
  }

  // Old writers did not save a relation. Require a unique same-second pair and preserve all ambiguous rows.
  const legacyGroups = new Map<string, { notes: AuditEntry[]; todos: AuditEntry[] }>()
  function addLegacy(entry: AuditEntry, content: string, kind: 'notes' | 'todos') {
    const identity = recordIdentity(entry)
    const millisecond = Date.parse(entry.occurredAt)
    if (!identity || !content.trim() || !Number.isFinite(millisecond)) return
    const key = JSON.stringify([...identity, Math.floor(millisecond / 1000), content])
    const group = legacyGroups.get(key) ?? { notes: [], todos: [] }
    group[kind].push(entry)
    legacyGroups.set(key, group)
  }
  for (const note of notes) if (!combined.has(note.id)) addLegacy(note, note.detail, 'notes')
  for (const todo of todos) {
    if (!todo.relatedProjectNoteId && todo.detail.startsWith('创建待办并推送给 ') && todo.detail.includes('：'))
      addLegacy(todo, todoRecordDetail(todo).content, 'todos')
  }
  for (const group of legacyGroups.values()) {
    if (group.notes.length !== 1 || group.todos.length !== 1) continue
    const [note] = group.notes
    const [todo] = group.todos
    if (auditFraction(note) <= auditFraction(todo)) combined.add(note.id)
  }

  return combined.size ? entries.filter(entry => !combined.has(entry.id)) : entries
}
