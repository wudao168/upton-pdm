import { computed, reactive, ref, shallowRef, type Ref } from 'vue'
import { connectedArea, indexBoard, isMainProject, translateArea } from './allocation'
import type { WorkshopCommand } from './api'
import { workshopCellKind, type WorkshopAction, type WorkshopBoard, type WorkshopMode, type WorkshopPickKind } from './types'

export type Task = 'allocate' | 'release' | 'resize' | 'move'
export function useWorkshopAllocation(board: Ref<WorkshopBoard | undefined>, mode: Ref<WorkshopMode>, date: Ref<string>) {
  const index = computed(() => board.value && indexBoard(board.value))
  const selected = shallowRef<string[]>([])
  const undo = shallowRef<string[][]>([])
  const task = ref<Task>('allocate')
  const action = ref<WorkshopAction>('add')
  const source = ref('')
  const detail = computed(() => index.value?.cells.get(source.value))
  const projectId = computed(() => detail.value?.projectId ?? '')
  const project = computed(() => index.value?.projects.get(projectId.value))
  const total = computed(() => index.value?.totals.get(projectId.value)?.cells ?? [])
  const region = computed(() => board.value && source.value ? connectedArea(board.value.plan, total.value, source.value) : [])
  const menu = ref<{ x: number; y: number }>()
  const notice = ref('')
  const form = reactive({ projectId: '', startDate: '', expectedReleaseDate: null as string | null, remark: '', color: '#64B7A7' })
  const chosen = computed(() => {
    const p = index.value?.projects.get(form.projectId)
    return p && isMainProject(p) ? p : undefined
  })
  const editable = computed(() => !!project.value?.canAssign && !!board.value && date.value >= board.value.today)
  const editing = computed(() => task.value !== 'allocate')
  const dirty = computed(() => editing.value || selected.value.length > 0)
  const different = computed(() => {
    if (!['move', 'resize'].includes(task.value)) return selected.value.length > 0
    const previous = new Set(region.value)
    return selected.value.length > 0 && (selected.value.length !== previous.size || selected.value.some(key => !previous.has(key)))
  })

  function choose(id: string) {
    form.projectId = id
    const delivery = chosen.value?.deliveryDate
    form.expectedReleaseDate = delivery && delivery >= form.startDate ? delivery : null
    form.color = index.value?.mainTotals.get(id)?.color ?? index.value?.nextColor ?? '#64B7A7'
  }

  function reset(key = '') {
    source.value = key
    menu.value = undefined
    notice.value = ''
    selected.value = []
    undo.value = []
    task.value = 'allocate'
    action.value = 'add'
    form.startDate = date.value
    form.remark = ''
    choose('')
  }

  function start(operation: Task, wholeRegion = false) {
    if (!editable.value || !projectId.value) return
    mode.value = 'assign'
    menu.value = undefined
    notice.value = ''
    task.value = operation
    undo.value = []
    selected.value = operation === 'release' && !wholeRegion ? [] : [...region.value]
    action.value = operation === 'move' ? 'move' : operation === 'release' && !wholeRegion ? 'erase' : 'add'
  }

  function select(next: string[]) {
    undo.value = [...undo.value.slice(-39), selected.value]
    selected.value = next
  }
  function undoPick() {
    const previous = undo.value.at(-1)
    if (!previous) return
    selected.value = previous
    undo.value = undo.value.slice(0, -1)
    notice.value = ''
  }

  function pick(keys: string[], kind: WorkshopPickKind, client?: { x: number; y: number }) {
    if (!index.value || !board.value || !keys.length) return
    menu.value = undefined
    notice.value = ''
    const key = keys[0], hit = index.value.cells.get(key)
    if (keys.length === 1 && index.value.reserved.has(key)) {
      if (source.value && !dirty.value) reset()
      notice.value = '此格已有后续预约，请切换日期查看或选择其他位置。'
      return
    }
    if (mode.value === 'view' || (!editing.value && hit && !selected.value.length && (kind === 'click' || kind === 'context'))) {
      reset(hit ? key : '')
      if (hit && kind === 'context' && editable.value && client) {
        menu.value = { x: Math.max(4, Math.min(client.x, window.innerWidth - 170)), y: Math.max(4, Math.min(client.y, window.innerHeight - 205)) }
      }
      return
    }
    if (mode.value !== 'assign') return
    if (kind === 'context') {
      notice.value = '请先确认或取消当前选区，再切换到其他操作。'
      return
    }
    if (task.value === 'move') {
      const start = keys.length > 1 ? key : source.value
      const next = translateArea(board.value.plan, region.value, start, keys.at(-1)!, index.value.occupied)
      if (next) select(next)
      else notice.value = '请从原区域拖到完整的空闲范围，不能超出车间或覆盖其他占用。'
      return
    }
    if (!editing.value && source.value) reset()
    const changes = new Set(selected.value)
    const allowed = task.value === 'resize' ? new Set(region.value) : null
    let skipped = 0
    for (const id of keys) {
      const entry = index.value.cells.get(id)
      if (task.value === 'release' ? entry?.projectId !== projectId.value :
          workshopCellKind(board.value.plan, id) || index.value.reserved.has(id) || (entry && !allowed?.has(id))) {
        skipped++
        continue
      }
      if (action.value === 'subtract' || (kind === 'click' && changes.has(id))) changes.delete(id)
      else changes.add(id)
    }
    if (skipped < keys.length) select([...changes])
    if (skipped) notice.value = task.value === 'release'
      ? '已跳过 ' + skipped + ' 格，只能释放当前项目占用的格子。'
      : '跳过 ' + skipped + ' 个已占用或不可分配的格子。'
  }

  function allocation(): WorkshopCommand | undefined {
    if (!different.value) return
    if (editing.value) {
      if (!editable.value || !detail.value || task.value === 'release') return
      if (project.value && !isMainProject(project.value) && selected.value.length > region.value.length) {
        notice.value = '子项目已有占用只能移动或缩减。新增场地请选择主项目。'
        return
      }
      return { projectId: projectId.value, cells: selected.value, replaceCells: region.value, color: detail.value.color,
        startDate: detail.value.startDate, expectedReleaseDate: detail.value.expectedReleaseDate, remark: detail.value.remark }
    }
    if (!chosen.value?.canAssign) { notice.value = '请选择有分配权限的主项目。'; return }
    if (!form.startDate || form.startDate < (board.value?.today ?? '') || (form.expectedReleaseDate && form.expectedReleaseDate < form.startDate)) {
      notice.value = '进场日期不能早于今天，预计释放日期不能早于进场日期。'
      return
    }
    return { ...form, cells: selected.value, expectedReleaseDate: form.expectedReleaseDate || null }
  }

  return { index, selected, undo, task, action, source, detail, projectId, project, total, region, menu, notice, form, chosen,
    editable, editing, dirty, different, reset, start, choose, select, undoPick, pick, allocation }
}
