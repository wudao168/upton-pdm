import { computed, onBeforeUnmount, ref, shallowRef, watch, type Ref } from 'vue'
import { readProjectWorkbench } from '../api'
import { effectiveTasks, isEffective, nextTask, progress, stageName, validDate, type WorkbenchData } from '../projectWorkbench'
import { splitKey } from './mapGeometry'
import type { indexBoard } from './allocation'
import type { WorkshopAllocation, WorkshopPlan } from './types'

type Index = ReturnType<typeof indexBoard>
export const tourSeconds = [5, 10, 15, 30] as const
const dueSoonDays = 3
const workbenchRefresh = 120_000
const dayMs = 86_400_000
export function occupiedProjects(index: Index, plan: WorkshopPlan, day: string) {
  const halls = new Map(plan.halls.map(h => [h.id, h.name]))
  return Array.from(index.mainTotals, ([id, total]) => {
    const project = index.projects.get(id)!
    const counts = new Map<string, number>()
    const batches = new Set<WorkshopAllocation>()
    for (const key of total.cells) {
      const hall = splitKey(key).id
      counts.set(hall, (counts.get(hall) || 0) + 1)
      batches.add(index.cells.get(key)!)
    }
    const positions = Array.from(counts, ([key, count]) => ({ name: halls.get(key) || key, count }))
    const entries = Array.from(batches, entry => ({
      ...entry, manageable: !!entry.projectId && !!index.projects.get(entry.projectId)?.canAssign,
    }))
    const manageKey = entries.find(e => e.manageable)?.cells[0]
    const start = entries.map(b => b.startDate).sort()[0]
    const end = entries.map(b => b.expectedReleaseDate).filter((d): d is string => !!d).sort()[0]
    const days = end ? Math.round((Date.parse(end) - Date.parse(day)) / dayMs) : undefined
    const urgency = days == null || days > dueSoonDays ? '' : days < 0 ? 'late' : 'soon'
    const dueText = days == null ? '释放待定' : days < 0 ? '逾期 ' + (-days) + ' 天'
      : days === 0 ? '今天到期' : days <= dueSoonDays ? days + ' 天后到期' : end.slice(5) + ' 到期'
    return {
      ...total, id, project, positions, start, end, days, urgency, dueText, entries, manageKey,
      location: positions.map(p => p.name).join('、'),
      search: [project.code, project.name, project.customerName, project.executionUnitName].filter(Boolean).join(' ').toLowerCase(),
    }
  }).sort((a, b) => (a.days ?? Infinity) - (b.days ?? Infinity) || b.cells.length - a.cells.length || a.search.localeCompare(b.search, 'zh-CN'))
}
export type OccupiedProject = ReturnType<typeof occupiedProjects>[number]

export function projectDetails(data: WorkbenchData, ids: ReadonlySet<string>) {
  const risks = new Map<string, string[]>()
  for (const risk of data.risks) {
    if (risk.closed || !ids.has(risk.projectId)) continue
    const items = risks.get(risk.projectId) ?? []
    items.push(risk.title)
    risks.set(risk.projectId, items)
  }
  const result = new Map<string, {
    scheduled: boolean; stage: string; percent: number | null; assembly: string; next: string; milestone: string; risks: string[]; openIssues?: number | null
  }>()
  for (const item of data.projects) {
    const id = item.project.id
    if (!ids.has(id)) continue
    const tasks = effectiveTasks(item)
    const assembly = tasks.filter(task => task.stage === 'Assembly')
    const next = nextTask(item)
    const nextNode = tasks.filter(t => t.isMilestone && t.status !== 'Completed' && !validDate(t.actualFinish) && validDate(t.plannedFinish))
      .sort((a,b) => a.plannedFinish.localeCompare(b.plannedFinish))[0]
    result.set(id, {
      scheduled: isEffective(item), stage: isEffective(item) ? stageName(item) : item.plan ? '计划未生效' : '未排程',
      percent: progress(item),
      assembly: assembly.length ? assembly.filter(t => t.status === 'Completed').length + ' / ' + assembly.length + ' 项完成' : '',
      next: next ? next.name + ' · ' + next.plannedFinish : '',
      milestone: nextNode ? nextNode.name + ' · ' + nextNode.plannedFinish : '',
      risks: risks.get(id) ?? [], openIssues: item.oplOpenCount,
    })
  }
  return result
}
export type StatusDetails = ReturnType<typeof projectDetails>

// The plan is a separate, permission-filtered summary. Never request it per cell or per rotation.
export function useWorkshopDetails(token: () => string) {
  const extra = shallowRef<StatusDetails>(new Map())
  const state = ref<'idle'|'loading'|'ready'|'failed'>('idle')
  let seq = 0, stamp = 0, scope = ''
  async function update(data: Index | undefined, day: string, silent = false) {
    const ids = new Set(data?.mainTotals.keys())
    const key = JSON.stringify([day, ...Array.from(ids).sort()])
    if (!data || day !== data.today || !ids.size) {
      seq++
      scope = ''
      extra.value = new Map()
      state.value = 'idle'
      return
    }
    if (silent && key === scope && (state.value === 'loading' || (state.value === 'ready' && Date.now() - stamp < workbenchRefresh))) return
    const run = ++seq
    if (key !== scope || !silent) extra.value = new Map()
    scope = key
    state.value = 'loading'
    try {
      const result = await readProjectWorkbench('', token(), 'company', { summaryOnly: true })
      if (run !== seq) return
      extra.value = projectDetails(result, ids)
      stamp = Date.now()
      state.value = 'ready'
    } catch {
      if (run !== seq) return
      extra.value = new Map()
      state.value = 'failed'
    }
  }
  onBeforeUnmount(() => { seq++ })
  return { extra, state, update }
}

export function useWorkshopTour(rows: Ref<OccupiedProject[]>, enabled: () => boolean, reduced: Ref<boolean>) {
  const focused = ref('')
  const paused = ref(reduced.value)
  const interval = ref<number>(30)
  const position = computed(() => rows.value.findIndex(row => row.id === focused.value))
  const playing = computed(() => !paused.value && enabled() && !!rows.value.length)
  let handle: number | undefined
  function focus(id: string) {
    paused.value = true
    focused.value = id
  }
  function advance(delta: number) {
    const count = rows.value.length
    if (!count) return
    const i = position.value
    focused.value = rows.value[(i < 0 ? (delta < 0 ? count - 1 : 0) : (i + count + delta) % count)].id
  }
  function toggle() {
    if (paused.value && position.value < 0) advance(1)
    paused.value = !paused.value
  }
  watch(reduced, value => { if (value) paused.value = true })
  watch(rows, current => {
    if (position.value < 0) focused.value = current[0]?.id ?? ''
  }, { immediate: true })
  // Watch stable values so an unchanged fullscreen refresh doesn't restart the same project.
  watch([playing, interval, focused, () => rows.value.length], () => {
    window.clearTimeout(handle)
    if (!playing.value || rows.value.length < 2) return
    handle = window.setTimeout(() => advance(1), interval.value * 1000)
  }, { immediate: true })
  onBeforeUnmount(() => window.clearTimeout(handle))
  return { focused, playing, paused, position, interval, focus, toggle, advance }
}
