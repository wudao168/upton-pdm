import type { ReviewEntry, ReviewProgress } from '../src/releaseReviewProgress'

export function entry(key: string, kind: ReviewEntry['kind'] = 'item', complete = false): ReviewEntry {
  const requiredMs = kind === 'item' ? 2000 : 5000
  return { key, id: key, kind, label: key, detail: '审批明细', requiredMs, elapsedMs: complete ? requiredMs : 0, complete, pageCount: 1, pagesMs: [complete ? requiredMs : 0] }
}

export function progress(entries: ReviewEntry[] = []): ReviewProgress {
  return {
    revision: 'rev1', entries,
    timing: { drawingSeconds: 5, itemSeconds: 2, nodeSeconds: 5, sheetSeconds: 2, idleSeconds: 60 },
    elapsedMs: entries.reduce((total, item) => total + item.elapsedMs, 0),
    remainingMs: entries.reduce((total, item) => total + item.requiredMs - item.elapsedMs, 0),
    complete: entries.every(item => item.complete),
  }
}
