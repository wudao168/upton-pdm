<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, shallowRef } from 'vue'
import { ElMessageBox } from 'element-plus'
import { Maximize, Minimize, RefreshCw, Undo2, History, Eraser, Play, Pause, ChevronLeft, ChevronRight, SlidersHorizontal, ListChecks, Grid2X2, Gauge, SquareDashed, BrickWall, Ruler, Move } from '@lucide/vue'
import { useBoardPresentation } from '../useBoardPresentation'
import { PdmApiError } from '../api'
import WorkshopMap from '../workshop/WorkshopMap.vue'
import WorkshopStatus from '../workshop/WorkshopStatus.vue'
import { occupiedProjects, tourSeconds, useWorkshopDetails, useWorkshopTour, type OccupiedProject } from '../workshop/workshopStatus'
import { isMainProject, utilisation } from '../workshop/allocation'
import { readWorkshop, writeWorkshop, workshopError, type WorkshopCommand } from '../workshop/api'
import { useWorkshopAllocation } from '../workshop/useWorkshopAllocation'
import { splitKey } from '../workshop/mapGeometry'
import type { WorkshopBoard, WorkshopMode, WorkshopPlan, WorkshopProject } from '../workshop/types'

const props = defineProps<{ token: string }>()
const root = ref<HTMLElement>()
const board = shallowRef<WorkshopBoard>()
const mode = ref<WorkshopMode>('view')
const date = ref('')
const loading = ref(false)
const saving = ref(false)
const error = ref('')
const status = ref('')
const busy = computed(() => loading.value || saving.value)
const search = ref('')
const historyOpen = ref(false)
const settingsOpen = ref(false)
const selectedCell = ref('')
const { extra, state: planState, update: updateDetails } = useWorkshopDetails(() => props.token)
const draft = shallowRef<WorkshopPlan[]>([])
const plan = computed(() => draft.value.at(-1) ?? board.value?.plan)
const historical = computed(() => !!board.value && date.value < board.value.today)
const canManage = computed(() => board.value?.canManage && date.value === board.value.today)
const canAssign = computed(() => board.value?.canAssign && !historical.value)
const planTabs = [{ value: 'arrange', title: '车间布局', icon: Move }, { value: 'facility', title: '设施布置', icon: BrickWall }, { value: 'sizes', title: '尺寸设置', icon: Ruler }] as const
const planning = computed(() => mode.value !== 'view' && mode.value !== 'assign')
const {
  index, selected, undo, task, action, source, detail, projectId, project, total, region, menu, notice, form, chosen,
  editable, editing, dirty, different, reset, start, choose, select, undoPick, pick, allocation,
} = useWorkshopAllocation(board, mode, date)
const { fullscreen, fullscreenError, toggleFullscreen, reducedMotion, togglePlayback, playing: visible } = useBoardPresentation(
  () => !!board.value, () => root.value, refreshScreen, 30_000,
)
// Only data changes here, so the periodic refresh does not require motion.
if (reducedMotion.value) togglePlayback()
const stats = computed(() => plan.value && index.value && utilisation(plan.value, index.value.occupied))
const unit = computed(() => plan.value ? plan.value.cellHeight * plan.value.cellWidth : 0)
const areaValue = (cells: number) => (cells * unit.value).toLocaleString('zh-CN', { maximumFractionDigits: 4 })
const area = (cells: number) => areaValue(cells) + ' m²'
const occupiedNow = computed(() => (stats.value?.used ?? 0) - (index.value?.reserved.size ?? 0))
const metrics = computed(() => {
  if (!stats.value) return []
  const { capacity, used } = stats.value
  return [
    { label: '已分配', icon: Grid2X2, value: areaValue(occupiedNow.value), suffix: 'm²' },
    { label: '剩余可分配', icon: SquareDashed, value: areaValue(capacity - used), suffix: 'm²' },
    { label: '场地利用率', icon: Gauge, value: capacity ? (occupiedNow.value * 100 / capacity).toFixed(1) : '—', suffix: capacity ? '%' : '' },
  ]
})
const label = (p: WorkshopProject) => [p.code, p.name].filter(Boolean).join(' · ')
const choices = computed(() => board.value?.projects.filter(p => p.canAssign && isMainProject(p)) ?? [])
const rows = computed(() => index.value && plan.value ? occupiedProjects(index.value, plan.value, date.value) : [])
const list = computed(() => {
  const query = search.value.trim().toLowerCase()
  return query ? rows.value.filter(row => row.search.includes(query)) : rows.value
})
const { playing, focused, paused, interval, position, focus, toggle, advance } = useWorkshopTour(list,
  () => visible.value && mode.value === 'view' && !historyOpen.value && !settingsOpen.value &&
    !busy.value && !search.value.trim() && !menu.value && date.value === board.value?.today, reducedMotion)
const unsaved = computed(() => dirty.value || !!form.projectId || !!form.remark.trim() || !!form.expectedReleaseDate ||
  (!!form.startDate && form.startDate !== date.value))
const inView = computed(() => mode.value === 'view')
const allocationMode = computed(() => mode.value === 'assign')
function location(keys: string[]) {
  const ids = new Set(keys.map(k => splitKey(k).id))
  return plan.value?.halls.filter(h => ids.has(h.id)).map(h => h.name).join('、') || ''
}
const regionText = computed(() => location(selected.value))
const from = computed(() => {
  const p = splitKey(source.value)
  return source.value ? location([source.value]) + ' · 第 ' + (p.x + 1) + ' 列，第 ' + (p.y + 1) + ' 行' : ''
})
const title = computed(() => ({ allocate: '当前选区', move: '移动位置', resize: '调整范围', release: '部分释放' })[task.value])
let request: AbortController | undefined
let mounted = true
function refreshScreen() {
  if (fullscreen.value && !busy.value && inView.value && !unsaved.value && !historyOpen.value) {
    void load(date.value === board.value?.today ? '' : date.value, true)
  }
}

async function confirmAction(text: string, heading: string, ok: string, danger = false) {
  try {
    await ElMessageBox.confirm(text, heading, {
      confirmButtonText: ok, cancelButtonText: '取消', type: 'warning',
      confirmButtonClass: danger ? 'pdm-danger-action' : '', closeOnClickModal: false,
    })
    return mounted
  } catch { return false }
}

function resetMode(next: WorkshopMode) {
  mode.value = next
  status.value = ''
  historyOpen.value = false
  reset()
}

function toTop() {
  void nextTick(() => {
    const side = root.value?.querySelector<HTMLElement>('.wm-side')
    if (side) side.scrollTop = 0
  })
}
async function changeMode(next: WorkshopMode) {
  settingsOpen.value = false
  if (busy.value || next === mode.value) return
  const mainTab = next === 'view' || next === 'assign'
  const leave = draft.value.length && mainTab
  if ((leave || (!mainTab && unsaved.value)) &&
      !await confirmAction('切换后会放弃尚未提交的更改。', '切换操作', '放弃更改', true)) return
  if (leave) draft.value = []
  if (mainTab && !planning.value) {
    // The status tab has its own focus, independent of any unfinished assignment.
    menu.value = undefined
    notice.value = status.value = ''
    historyOpen.value = false
    mode.value = next
  } else resetMode(next)
  if (next !== 'view' || !focused.value) toTop()
}
async function manage(item: OccupiedProject, append: boolean, batchKey?: string) {
  if (!canAssign.value || busy.value || fullscreen.value) return
  const selectedBatch = item.entries.find(e => e.manageable && e.cells.includes(selectedCell.value))
  const key = batchKey || (selectedBatch ? selectedCell.value : item.manageKey)
  const owner = key && index.value?.cells.get(key)?.projectId
  if (append ? !item.project.canAssign : !owner || !index.value?.projects.get(owner)?.canAssign) return
  if (unsaved.value && !await confirmAction('继续将清除原有分配草稿。', '切换项目操作', '继续', true)) return
  reset(append ? '' : key)
  if (append) choose(item.id)
  await changeMode('assign')
}
function inspect(id: string) {
  selectedCell.value = ''
  focus(id)
  notice.value = ''
}
function onPick(...args: Parameters<typeof pick>) {
  if (!inView.value) { pick(...args); return }
  const [keys, kind] = args
  const key = keys[0], hit = index.value?.statusOccupied.get(key)
  menu.value = undefined
  if (kind === 'context' && !fullscreen.value && !unsaved.value && hit?.projectId) pick(...args)
  else if (!unsaved.value && source.value) reset()
  selectedCell.value = ''
  notice.value = ''
  if (hit?.projectId) {
    search.value = ''
    inspect(hit.projectId)
    selectedCell.value = key
  }
  if (hit && !hit.projectId) notice.value = index.value?.reserved.has(key)
    ? '此格已有后续预约，请切换日期查看。' : '已占用。当前账号无权查看该主项目资料。'
  else if (kind === 'context' && unsaved.value) notice.value = '请先处理「场地分配」中未提交的选区或表单。'
}
function step(delta: number) {
  paused.value = true
  advance(delta)
}
function resume() {
  if (search.value.trim()) search.value = ''
  toggle()
}

async function load(day = '', silent = false) {
  request?.abort()
  const current = request = new AbortController()
  if (!silent) loading.value = true
  const original = board.value
  try {
    const result = await readWorkshop(props.token, day, current.signal)
    if (!mounted || current.signal.aborted || current !== request) return false
    error.value = ''
    if (silent && (!fullscreen.value || mode.value !== 'view' || original !== board.value)) return false
    board.value = result
    date.value = day || result.today
    if (!silent) search.value = ''
    void updateDetails(index.value, date.value, silent)
    draft.value = []
    if (mode.value === 'assign' && !canAssign.value || planning.value && !canManage.value) mode.value = 'view'
    reset(silent && source.value && result.allocations.some(a => a.cells.includes(source.value)) ? source.value : '')
    return true
  } catch (e) {
    if (mounted && !current.signal.aborted && current === request) {
      error.value = workshopError(e)
      if (e instanceof PdmApiError && [401, 403].includes(e.status)) {
        void updateDetails(undefined, day)
        board.value = undefined
        draft.value = []
        resetMode('view')
      }
    }
    return false
  } finally {
    if (current === request) loading.value = false
  }
}

async function refresh(day = date.value) {
  if (busy.value) return
  if ((unsaved.value || draft.value.length) && !await confirmAction('重新读取布局会清除当前未提交的更改。', '重新读取', '继续', true)) return
  status.value = ''
  if (await load(day)) historyOpen.value = false
}

async function commit(command: WorkshopCommand, success: string, day = date.value) {
  if (!board.value || busy.value || historical.value) return
  saving.value = true
  const version = board.value.version
  status.value = error.value = notice.value = ''
  try {
    await writeWorkshop(props.token, version, command)
    if (!mounted) return
    draft.value = []
    reset()
    if (await load(day)) {
      status.value = success
      if ('startDate' in command) {
        mode.value = 'view'
        const id = index.value?.projects.get(command.projectId)?.rootProjectId ?? command.projectId
        if (index.value?.mainTotals.has(id)) focused.value = id
      }
    } else {
      void updateDetails(undefined, day)
      board.value = undefined
      error.value = success + '，但新布局读取失败，请刷新核对。'
    }
  } catch (e) {
    if (!mounted) return
    error.value = workshopError(e)
    if (e instanceof PdmApiError && e.status === 0) error.value = '未收到提交回执，请先刷新核对变更记录，避免重复操作。'
    if (e instanceof PdmApiError && [401, 403].includes(e.status)) {
      const msg = error.value
      void updateDetails(undefined, day)
      board.value = undefined
      draft.value = []
      resetMode('view')
      await load(day)
      error.value = msg
    }
  } finally { saving.value = false }
}

function updatePlan(next: WorkshopPlan) {
  if (!busy.value && canManage.value) {
    draft.value = [...draft.value.slice(-39), next]
    status.value = ''
  }
}

async function savePlan() {
  if (!plan.value || !board.value || !draft.value.length || busy.value) return
  const base = board.value.plan
  const next = plan.value
  const resized = base.cellWidth !== next.cellWidth || base.cellHeight !== next.cellHeight ||
    base.halls.some(h => !next.halls.some(n => h.id === n.id && h.width === n.width && h.height === n.height))
  if (resized && !await confirmAction('车间或单元格尺寸、数量将发生变化。已分配和预约的位置会在保存前重新核对。', '保存车间布局', '确认保存')) return
  await commit({ plan: next }, '车间布局和设施已保存')
}

function submit() {
  const command = allocation()
  if (command) void commit(command, editing.value ? '项目占用范围已调整' : '已分配 ' + area(selected.value.length), editing.value ? date.value : form.startDate)
}

async function release(all: boolean) {
  menu.value = undefined
  if (busy.value || !editable.value || !project.value) return
  const cells = all ? total.value : selected.value
  if (!cells.length) return
  const whole = cells.length === total.value.length
  const warning = date.value > (board.value?.today ?? '') ? '此操作立即释放已占用位置，并取消选中的未来预约。' : ''
  const text = '确认释放“' + label(project.value) + '”在' + location(cells) + '的' + (whole ? '全部 ' : '所选 ') +
    cells.length + ' 格（' + area(cells.length) + '）？' + warning + '项目资料、固定设施和历史记录将保留。'
  if (await confirmAction(text, whole ? '全部释放' : '释放选中区域', '确认释放', true)) {
    await commit({ projectId: projectId.value, date: date.value, cells, all: whole }, '已释放 ' + area(cells.length))
  }
}

const canUndo = computed(() => !busy.value && (draft.value.length || (allocationMode.value && undo.value.length) ||
  (!unsaved.value && !historical.value && board.value?.canUndo)))
async function undoLast() {
  if (!canUndo.value) return
  if (draft.value.length) draft.value = draft.value.slice(0, -1)
  else if (allocationMode.value && undo.value.length) undoPick()
  else if (await confirmAction('将恢复本人最近一次场地操作前的布局和分配。撤销也会保留记录。', '撤销场地操作', '确认撤销'))
    await commit({ undo: true }, '已撤销最近一次操作')
}
function keyboard(e: KeyboardEvent) {
  if (e.key === 'Escape') { menu.value = undefined; settingsOpen.value = false }
  if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'z' && !(e.target as Element)?.closest('input,textarea,[contenteditable]')) {
    e.preventDefault()
    void undoLast()
  }
}
async function present() {
  if (mode.value !== 'view') await changeMode('view')
  if (mode.value === 'view') { historyOpen.value = false; await toggleFullscreen() }
}
function outside(e: Event) {
  if (!(e.target as Element)?.closest('.wl-config')) settingsOpen.value = false
  if (!(e.target as Element)?.closest('.workshop-popup')) menu.value = undefined
}
onMounted(() => {
  void load()
  document.addEventListener('pointerdown', outside)
})
onBeforeUnmount(() => {
  mounted = false
  request?.abort()
  document.removeEventListener('pointerdown', outside)
})
</script>
<template>
  <div ref="root" class="workshop-layout" :class="{ 'wl-present': fullscreen }" @keydown="keyboard">
    <div v-if="!board && !busy" class="wl-actions"><button type="button" @click="refresh()">刷新</button></div>
    <div v-if="error || fullscreenError" class="wl-alert" role="alert">{{ error || fullscreenError }}</div>
    <div v-if="busy || notice || status || draft.length" class="wl-feedback" role="status">{{ saving ? '正在提交并核对场地…' : loading ? '正在读取场地…' : notice || status || '布局暂未保存，可继续调整后统一保存。' }}</div>
    <template v-if="board && plan && index && stats">
      <div v-if="historical" class="wl-feedback">历史布局仅供查看，显示当日最后一次保存的结果。</div>
      <div v-else-if="date > board.today" class="wl-feedback">正在查看未来预约。新增分配可指定进场日期，移动和释放会立即生效。</div>
      <div v-if="historyOpen" class="wl-history">
        <div class="wl-between"><strong>变更记录</strong><button type="button" @click="historyOpen = false">收起</button></div>
        <div v-if="!board.history.length" class="wl-empty">暂无变更记录</div>
        <div v-else class="wl-scroll"><table>
          <thead><tr><th>时间</th><th>操作人</th><th>操作</th><th>项目名称</th><th>格数</th><th>位置</th></tr></thead>
          <tbody><tr v-for="event in board.history" :key="event.version">
            <td>{{ new Date(event.at).toLocaleString('zh-CN', { hour12: false }) }}</td>
            <td>{{ event.actorName || '姓名待补充' }}</td><td>{{ event.action }}</td><td>{{ event.projectName || '—' }}</td>
            <td>{{ event.cellCount || '—' }}</td>
            <td>
              <details v-if="event.cells.length || event.previousCells.length">
                <summary>查看坐标</summary>
                <div v-if="event.previousCells.length">原位置 {{ event.previousCells.join('、') }}</div>
                <div>操作位置 {{ event.cells.join('、') }}</div>
              </details>
              <span v-else>—</span>
            </td>
          </tr></tbody>
        </table></div>
      </div>
      <WorkshopMap :plan="plan" :mode="mode" :disabled="busy" :selected="allocationMode ? selected : undefined" :occupied="inView ? index.statusOccupied : index.occupied"
        :highlight="allocationMode ? projectId : ''" :focus-project-id="inView ? focused : ''" :animate-focus="playing && !reducedMotion"
        :action="allocationMode ? action : 'add'" :fullscreen="fullscreen" @update:plan="updatePlan" @pick="onPick">
        <template #toolbar>
          <div class="wl-actions wl-mapbar">
            <template v-if="!fullscreen">
              <el-date-picker type="date" aria-label="查看日期" :model-value="date" value-format="YYYY-MM-DD" format="YYYY-MM-DD"
                :disabled="busy" :clearable="false" @update:model-value="refresh($event)" />
              <button v-if="date !== board.today" type="button" @click="refresh('')">今天</button>
              <button type="button" aria-label="变更记录" title="变更记录" :aria-pressed="historyOpen" @click="historyOpen = !historyOpen"><History /></button>
              <button v-if="!historical" type="button" aria-label="撤销" title="撤销" :disabled="!canUndo" @click="undoLast"><Undo2 /></button>
              <div v-if="canManage" class="wl-config">
                <button type="button" title="场地设置" aria-label="场地设置" aria-haspopup="true" :aria-expanded="settingsOpen"
                  :aria-pressed="planning || settingsOpen" @click="settingsOpen = !settingsOpen"><SlidersHorizontal /></button>
                <div v-if="settingsOpen" class="wl-options">
                  <button v-for="tab in planTabs" :key="tab.value" type="button" :aria-pressed="mode === tab.value"
                    :disabled="busy" @click="changeMode(tab.value)"><component :is="tab.icon" />{{ tab.title }}</button>
                </div>
              </div>
            </template>
            <b v-else>{{ date }}</b>
            <button type="button" aria-label="刷新" title="刷新" :disabled="busy" @click="refresh()"><RefreshCw /></button>
            <button type="button" :title="fullscreen ? '退出全屏' : '全屏'" :aria-label="fullscreen ? '退出全屏' : '全屏'"
              :disabled="busy" @click="present"><component :is="fullscreen ? Minimize : Maximize" /></button>
          </div>
        </template>
        <template #sideHeader>
          <div v-if="!fullscreen || planning" class="wl-head" :class="{ 'wm-card': planning }">
            <div v-if="!fullscreen" class="wl-tabs" role="tablist" aria-label="装配场地">
              <button v-if="canAssign" type="button" role="tab" :aria-selected="allocationMode"
                :disabled="busy" @click="changeMode('assign')"><Grid2X2 />场地分配<span v-if="unsaved" class="wl-mark">待提交</span></button>
              <button type="button" role="tab" :aria-selected="inView" :disabled="busy" @click="changeMode('view')"><ListChecks />项目状态</button>
            </div>
            <div v-if="planning" class="wl-between">
              <strong>{{ planTabs.find(tab => tab.value === mode)?.title }}</strong>
              <button type="button" data-pdm-primary :disabled="busy || !draft.length" @click="savePlan">保存布局</button>
            </div>
          </div>
          <div v-if="!planning" class="wl-summary pdm-stat-row--100" role="group" aria-label="场地概况">
            <article v-for="metric in metrics" :key="metric.label" class="pdm-stat-card">
              <span class="pdm-stat-card__label">
                <i class="pdm-stat-card__icon" aria-hidden="true"><component :is="metric.icon" :size="15" /></i>
                {{ metric.label }}
              </span>
              <strong>{{ metric.value }}<small v-if="metric.suffix">{{ metric.suffix }}</small></strong>
            </article>
          </div>
        </template>
        <template #default>
          <WorkshopStatus v-if="inView" :rows="list" :focus="focused" :details="extra" :plan-state="planState" :today="board.today"
            :day="date" :search="search" :masked="occupiedNow > 0" :area="area" :fullscreen="fullscreen" :readonly="fullscreen || !canAssign" :disabled="busy"
            @update:search="search = $event; paused = true" @inspect="inspect" @manage="manage">
            <template #tour>
              <div v-if="date === board.today" class="wl-tour">
                <span><span class="wl-lamp" :class="{ running: playing }"></span>{{ !rows.length ? '等待轮巡' : playing ? '自动轮巡' : '轮巡暂停' }}
                  <small>{{ position < 0 ? '—' : position + 1 }} / {{ list.length }}</small>
                </span>
                <div class="wl-actions">
                  <select v-model.number="interval" aria-label="轮巡间隔" title="按所选间隔切换到下一个项目">
                    <option v-for="seconds in tourSeconds" :key="seconds" :value="seconds">{{ seconds }} 秒</option>
                  </select>
                  <button type="button" aria-label="上一个项目" title="上一个项目" :disabled="list.length < 2" @click="step(-1)"><ChevronLeft /></button>
                  <button type="button" :aria-label="paused ? '继续轮巡' : '暂停轮巡'" :title="paused ? '继续轮巡' : '暂停轮巡'"
                    :disabled="busy || historyOpen || (!rows.length && !search)" @click="resume"><component :is="paused ? Play : Pause" /></button>
                  <button type="button" aria-label="下一个项目" title="下一个项目" :disabled="list.length < 2" @click="step(1)"><ChevronRight /></button>
                </div>
              </div>
            </template>
          </WorkshopStatus>
          <div v-else-if="detail && !editing" class="wm-card wl-card">
            <div class="wl-between"><strong>占用详情</strong><button type="button" @click="reset()">关闭</button></div>
            <template v-if="project">
              <strong class="wl-project-name"><i :style="{ background: detail.color }"></i>{{ label(project) }}</strong>
              <small v-if="!isMainProject(project)">此处为子项目已有占用。移动、缩减和释放仅影响该子项目，新增场地请选择主项目。</small>
              <small>{{ from }}</small>
              <div class="wl-between"><span>项目负责人</span><b>{{ project.managerName || '姓名待补充' }}</b></div>
              <div class="wl-between"><span>项目合计</span><b>{{ total.length }} 格 · {{ area(total.length) }}</b></div>
              <div class="wl-between"><span>当前连续区域</span><b>{{ region.length }} 格 · {{ area(region.length) }}</b></div>
              <div class="wl-between"><span>所点位置进场</span><span>{{ detail.startDate }}</span></div>
              <div class="wl-between"><span>预计释放</span><span>{{ detail.expectedReleaseDate || '未设置' }}</span></div>
              <small v-if="detail.remark">{{ detail.remark }}</small>
              <div v-if="editable && !fullscreen" class="wl-buttons">
                <button type="button" :disabled="busy" @click="start('resize')">调整范围</button>
                <button type="button" :disabled="busy" @click="start('move')">移动位置</button>
                <button type="button" :disabled="busy" @click="start('release')"><Eraser />部分释放</button>
                <button type="button" class="pdm-danger-action" :disabled="busy" @click="start('release', true)">释放该区域</button>
                <button type="button" class="pdm-danger-action" :disabled="busy" @click="release(true)">全部释放</button>
              </div>
            </template>
            <span v-else>已占用。当前账号无权查看该项目资料。</span>
          </div>
          <div v-else-if="mode === 'assign'" class="wm-card wl-card">
            <div class="wl-between"><strong>{{ title }}</strong>
              <button v-if="editing" type="button" :disabled="busy" @click="reset(source)">取消操作</button>
              <button v-else type="button" :disabled="!selected.length || busy" @click="select([])">清空选区</button>
            </div>
            <strong v-if="editing && project" class="wl-project-name">{{ label(project) }}</strong>
            <template v-if="task !== 'move'">
              <div class="wl-tools">
                <button type="button" :aria-pressed="action === 'add'" @click="action = 'add'">追加框选</button>
                <button type="button" :aria-pressed="action === 'subtract'" @click="action = 'subtract'">减去选区</button>
                <button v-if="task === 'release'" type="button" :aria-pressed="action === 'erase'" @click="action = 'erase'"><Eraser />橡皮擦</button>
                <button v-else type="button" :aria-pressed="action === 'paint'" @click="action = 'paint'">逐格涂选</button>
              </div>
              <small>{{ task === 'release' ? '涂抹或框选需要释放的格子，确认前保留原占用。' : '可多次框选或逐格点选，再点已选格可取消。' }}</small>
            </template>
            <small v-else>拖动原区域到空闲位置，或单击目标格作为所点位置的新坐标。确认后整体移动。</small>
            <div class="wl-selected" aria-live="polite">
              <span>已选 <b>{{ selected.length }}</b> 格</span><span>合计 <b>{{ area(selected.length) }}</b></span>
            </div>
            <div class="wl-between"><span>{{ regionText || '尚未选择' }}</span><small>每格 {{ plan.cellWidth }} × {{ plan.cellHeight }} m</small></div>
            <template v-if="!editing">
              <label>分配项目
                <el-select :model-value="form.projectId" placeholder="搜索主项目号或名称" filterable clearable :disabled="busy"
                  aria-label="分配项目" @update:model-value="choose($event || '')">
                  <el-option v-for="p in choices" :key="p.id" :value="p.id" :label="label(p)" />
                </el-select>
              </label>
              <div v-if="chosen" class="wl-between">
                <span>客户名称　{{ chosen.customerName || '—' }}</span>
                <span>事业部　{{ chosen.executionUnitName || '待分配' }}</span>
                <span>交货日期　{{ chosen.deliveryDate || '待补充' }}</span>
              </div>
              <div class="wl-between"><span>负责人　{{ chosen ? chosen.managerName || '姓名待补充' : '—' }}</span>
                <label class="wl-color">项目颜色 <input v-model="form.color" type="color" aria-label="项目颜色"></label>
              </div>
              <div class="wl-dates">
                <label>计划进场日期<el-date-picker v-model="form.startDate" type="date" value-format="YYYY-MM-DD" format="YYYY-MM-DD"
                  :clearable="false" aria-label="计划进场日期" /></label>
                <label>预计释放日期<el-date-picker v-model="form.expectedReleaseDate" type="date" value-format="YYYY-MM-DD" format="YYYY-MM-DD"
                  placeholder="可选" aria-label="预计释放日期" /></label>
              </div>
              <small>预计释放只作提醒，到期后仍保留占用。</small>
              <textarea v-model.trim="form.remark" maxlength="1000" rows="2" aria-label="分配备注" placeholder="备注（选填）"></textarea>
            </template>
            <div class="wl-actions">
              <button v-if="task === 'release'" type="button" class="pdm-danger-action" :disabled="busy || !selected.length" @click="release(false)">确认释放</button>
              <button v-else type="button" data-pdm-primary :disabled="busy || !different || (!editing && !chosen?.canAssign)" @click="submit">
                {{ task === 'move' ? '确认移动' : task === 'resize' ? '保存范围' : '确认分配' }}
              </button>
            </div>
          </div>
        </template>
      </WorkshopMap>
      <div v-if="menu && project && editable && !fullscreen" class="workshop-popup" :style="{ left: menu.x + 'px', top: menu.y + 'px' }">
        <strong>{{ project.code || project.name }}</strong>
        <button type="button" @click="start('resize')">调整范围</button>
        <button type="button" @click="start('move')">移动位置</button>
        <button type="button" @click="start('release')">部分释放</button>
        <button type="button" @click="start('release', true)">释放该区域</button>
        <button type="button" class="pdm-danger-action" @click="release(true)">全部释放</button>
      </div>
    </template>
  </div>
</template>


<style scoped>
.workshop-layout {
  display:flex; flex-direction:column; gap:8px; min-height:0; height:100%; min-width:0; flex:1;
  padding:5px 0 10px; overflow:auto; color:var(--pdm-text); background:var(--pdm-bg);
  font:var(--pdm-font-size-body)/1.5 var(--pdm-font-ui); font-variant-numeric:tabular-nums;
  container-type:inline-size; --wl-edge: var(--pdm-container-border, var(--pdm-border));
}
.workshop-layout > :not(.workshop-map) { flex:none; min-width:0; }
.workshop-layout.wl-present { padding:12px; }
.workshop-layout :is(.wl-between,.wl-tabs,.wl-actions,.wl-tools,.wl-selected,.wl-tour) {
  display:flex; gap:8px; flex-wrap:wrap; align-items:center;
}
.workshop-layout :is(.wl-between,.wl-selected) { justify-content:space-between; }
.workshop-layout button {
  display:inline-flex; align-items:center; justify-content:center; gap:4px; height:28px; min-width:80px;
  border-radius:999px; padding:0 10px; border:1px solid var(--wl-edge); background:var(--pdm-surface); color:var(--pdm-text);
}
.workshop-layout button :deep(svg) { width:14px; height:14px; }
.workshop-layout button:disabled { cursor:default; opacity:.55; }
.workshop-layout button:not([data-pdm-primary],.pdm-danger-action):hover:enabled { color:var(--pdm-link); background:var(--pdm-theme-accent-soft); }
.workshop-layout button:focus-visible { outline:2px solid var(--pdm-theme-accent); outline-offset:1px; }
.workshop-layout .wl-head { background:var(--pdm-bg); display:grid; flex:none; gap:8px; position:sticky; top:0; z-index:4; }
.workshop-layout .wl-tabs { padding:3px; border-radius:999px; background:var(--pdm-bg); gap:3px; }
.workshop-layout .wl-tabs button { flex:1; border:none; background:transparent; min-width:72px; color:var(--pdm-text-soft); }
.workshop-layout button[aria-pressed="true"] { color:var(--pdm-link); background:var(--pdm-theme-accent-soft); border-color:var(--pdm-theme-accent); }
.workshop-layout .wl-tabs button[aria-selected="true"] { font-weight:600; background:var(--pdm-surface); color:var(--pdm-text); box-shadow:0 1px 4px #0001; }
.wl-tabs button[aria-selected="true"] :deep(svg),.wl-mark { color:var(--pdm-theme-accent); }
.wl-mark { font-size:var(--pdm-font-size-caption); }
.wl-mapbar :deep(.el-date-editor.el-input) { width:132px; }
.workshop-layout .wl-mapbar,.workshop-layout .wl-tour .wl-actions { gap:5px; }
.workshop-layout :is(.wl-mapbar,.wl-tour) button[aria-label] {
  min-width:28px; width:28px; padding:0;
}
.wl-tour > span { white-space:nowrap; }
.wl-tour select { height:28px; padding:0 6px; border:1px solid var(--wl-edge); border-radius:999px; background:var(--pdm-surface); color:var(--pdm-text); }
.wl-tour small { margin-left:4px; }
.wl-lamp { display:inline-block; width:7px; height:7px; border-radius:50%; background:var(--pdm-text-soft); vertical-align:1px; margin-right:6px; }
.wl-lamp.running { background:var(--pdm-theme-accent); box-shadow:0 0 0 3px var(--pdm-theme-accent-soft); }
.wl-config { position:relative; }
.wl-options,.wl-history,.workshop-popup { background:var(--pdm-surface); padding:12px 16px; border-radius:var(--pdm-stat-card-radius); box-shadow:var(--pdm-stat-card-shadow); }
.wl-options { position:absolute; top:calc(100% + 6px); right:0; z-index:8; display:grid; gap:4px; padding:9px; }
.wl-options button { border:0; }
.wl-summary {
  display:grid; grid-template-columns:repeat(3,minmax(0,1fr)); gap:10px;
  container-type:inline-size; flex:none;
}
.workshop-layout .wl-summary > article.pdm-stat-card { justify-content:center; }
.workshop-layout .wl-summary > article.pdm-stat-card > span { font-size:14px; }
.workshop-layout .wl-summary > article.pdm-stat-card > strong { line-height:1.2; }
@container (max-width:520px) {
  .workshop-layout .wl-summary > article.pdm-stat-card { padding-inline:6px !important; }
  .workshop-layout .wl-summary > article.pdm-stat-card > span { font-size:var(--pdm-font-size-heading); gap:4px; line-height:16px; }
  .wl-summary .pdm-stat-card__icon { flex-basis:18px; height:18px; width:18px; }
  .wl-summary .pdm-stat-card__icon svg { width:12px; height:12px; }
  .workshop-layout .wl-summary > article.pdm-stat-card > strong { font-size:clamp(16px,5.3cqi,24px); }
}
.wl-card small { color:var(--pdm-text-soft); font-size:var(--pdm-font-size-caption); }
.wl-selected b { font-size:var(--pdm-font-size-heading); }
.wl-feedback, .wl-alert { padding: 7px 12px; color: var(--pdm-link); background: var(--pdm-theme-accent-soft); border-radius: 8px; }
.wl-alert { color: var(--pdm-danger); background: var(--pdm-danger-soft); }
.wl-card { display: grid; grid-template-columns: minmax(0,1fr); gap: 10px; overflow-wrap: anywhere; }
.wl-card :is(strong, b) { font-size: var(--pdm-font-size-heading); }
.wl-card :is(small) { font-size: var(--pdm-font-size-caption); }
.wl-card label { display: grid; gap: 5px; min-width: 0; }
.wl-card .wl-color { display: flex; align-items: center; }
.wl-color input { width: 34px; height: 24px; background: transparent; border: 1px solid var(--wl-edge); padding: 1px; border-radius: 6px; }
.wl-buttons { display: flex; gap: 8px; flex-wrap: wrap; }
.wl-dates { display: grid; grid-template-columns: repeat(2,minmax(0,1fr)); gap: 8px; }
.wl-tools button { flex: 1; padding: 0 5px; min-width: 70px; }
.wl-dates :deep(.el-input.el-date-editor) { width: 100%; min-width: 0; }
.wl-dates :deep(.el-input__wrapper) { padding: 0 7px; }
.wl-between :deep(.el-input) { width: 146px; }
.wl-card textarea { width: 100%; resize: vertical; padding: 6px 9px; border: 1px solid var(--wl-edge); border-radius: 8px; background: var(--pdm-surface); color: inherit; }
.wl-card textarea:focus { outline: 1px solid var(--pdm-theme-accent); }
.wl-selected { color: var(--pdm-link); background: var(--pdm-theme-accent-soft); border-radius: 12px; padding: 13px; }
.wl-project-name { display: inline-flex; gap: 8px; align-items: center; min-width: 0; overflow-wrap: anywhere; }
.wl-project-name i i { display: inline-block; width: 12px; height: 12px; border-radius: 3px; flex-shrink: 0; }
.workshop-popup { display: grid; position: fixed; width: 158px; z-index: 2080; gap: 3px; padding: 10px; }
.workshop-popup strong { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.wl-scroll { overflow: auto; max-height: 260px; margin-top: 8px; }
.wl-history table { width: 100%; min-width: 650px; border-collapse: collapse; }
.wl-history :is(th,td) { padding: 6px; text-align: center; vertical-align: middle; border-bottom: 1px solid var(--wl-edge); }
.wl-history details { max-width: 250px; overflow-wrap: anywhere; }
.wl-history summary { cursor: pointer; color: var(--pdm-link); }

@container (max-width: 740px) {
  .workshop-layout .wl-head { position:static; }
  .wl-tabs button { padding:0 6px; }
}
</style>
