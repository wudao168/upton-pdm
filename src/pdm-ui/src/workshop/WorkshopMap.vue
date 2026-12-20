<script setup lang="ts">
import { boardScale } from './mapGeometry'
import { computed, nextTick, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import { ElMessageBox } from 'element-plus'
import { Minus, Plus, Scan } from '@lucide/vue'
import WorkshopTools from './WorkshopTools.vue'
import { annotationCenter, annotationError, appendStroke, collide, edgeKeys, gridHit, mapView, metres, overlappingEdges, rectangleKeys, snappedHall, splitKey, totalCells, validatePlan, worldEdges, type GridHit, type GridPoint } from './mapGeometry'
import { facilityChip, facilityTools } from './facilityStyle'
import { paintFocus, paintMap, type AnnotationHit, type HallDrag, type ProjectLayers } from './mapPaint'
import { annotationTool, workshopKey, type WorkshopAnnotation, type WorkshopAction, type WorkshopHall, type WorkshopMode, type WorkshopOccupant, type WorkshopPickKind, type WorkshopPlan } from './types'

const props = withDefaults(defineProps<{
  plan: WorkshopPlan
  mode: WorkshopMode
  disabled?: boolean
  fullscreen?: boolean
  selected?: readonly string[]
  occupied: ReadonlyMap<string, WorkshopOccupant>
  highlight?: string
  focusProjectId?: string
  animateFocus?: boolean
  action?: WorkshopAction
}>(), { selected: () => [], action: 'add', animateFocus: true })
const emit = defineEmits<{
  'update:plan': [plan: WorkshopPlan]
  pick: [keys: string[], kind: WorkshopPickKind, client?: GridPoint]
}>()
const active = ref(props.plan.halls[0]?.id ?? '')
const owner = ref(''), tool = ref('pier')
const gap = ref(2), zoom = ref(1)
const message = ref(''), hint = ref('')
const canvas = ref<HTMLCanvasElement>(), viewport = ref<HTMLDivElement>()
const contour = ref<HTMLCanvasElement>()
const projectFocus = computed(() => props.mode === 'view' ? props.focusProjectId : undefined)
const layered = computed(() => !!projectFocus.value)
const editHighlight = computed(() => layered.value ? undefined : props.highlight)
const width = ref(0), height = ref(0)
const scroll = shallowRef({ x: 0, y: 0 })
const moving = shallowRef<HallDrag>()
const preview = shallowRef(new Set<string>())
const focus = shallowRef<GridHit>()
const editablePlan = computed(() => ['arrange', 'sizes', 'facility'].includes(props.mode))
const dark = ref(document.documentElement.dataset.pdmColorScheme === 'dark')
const tools = computed(() => facilityTools(props.plan, dark.value))
const isFacility = computed(() => props.mode === 'facility')
const annotating = computed(() => isFacility.value && tool.value === annotationTool)
const currentTool = computed(() => isFacility.value ? tools.value.get(tool.value) : undefined)
const placement = computed(() => currentTool.value?.kind ?? (tool.value === 'erase-edge' ? 'line' : 'cell'))
const isBrush = computed(() => props.mode === 'assign' && (props.action === 'paint' || props.action === 'erase'))
const isMovingProject = computed(() => props.mode === 'assign' && props.action === 'move')
const erasing = computed(() => isFacility.value ? tool.value.startsWith('erase-') : props.action === 'erase' || props.action === 'subtract')
const selected = computed(() => new Set(props.selected))
const board = ref<HTMLElement>()
const boardSize = ref({ width: 0, height: 0 })
const displayScale = computed(() => props.mode === 'view'
  ? boardScale(boardSize.value.width, boardSize.value.height, !!props.fullscreen) : 1)
const view = computed(() => mapView(props.plan, width.value, height.value, zoom.value, props.mode === 'arrange', displayScale.value))
const edges = computed(() => worldEdges(props.plan))
const count = computed(() => totalCells(props.plan))
const totalArea = computed(() => metres(props.plan.halls.reduce((n, h) => n + h.width * h.height, 0)))
const legend = computed(() => {
  const used = new Set(Object.values(props.plan.facilities))
  return [...tools.value.values()].filter(t => used.has(t.id) || t.id === currentTool.value?.id)
})

let noteHits: AnnotationHit[] = []
function noteAt(point: GridPoint) {
  return noteHits.find(b => point.x >= b.x && point.x <= b.x + b.w && point.y >= b.y && point.y <= b.y + b.h)?.note
}

type Gesture = { note?: WorkshopAnnotation; pointer: number; start: GridPoint; hall?: WorkshopHall; hit?: GridHit; last?: GridHit; stroke: Set<string>; pan?: GridPoint }
let drag: Gesture | undefined, frame = 0, layers: ProjectLayers | undefined
let observer: ResizeObserver | undefined, theme: MutationObserver | undefined
const keyOf = (p: GridHit) => workshopKey(p.id, p.x, p.y)
const reducedMotion = window.matchMedia?.('(prefers-reduced-motion: reduce)')
// Geometry, zoom and silent data refreshes can rebuild the canvas during a long
// tour. Preserve the project's start time until the tour itself changes.
let focusStarted: number | undefined
let stopFocus: (() => void) | undefined
function updateFocus() {
  stopFocus?.()
  stopFocus = undefined
  if (frame || !layers || !contour.value || !projectFocus.value) return
  // Begin the breathing cycle only after the base map is ready.
  if (props.animateFocus && !reducedMotion?.matches) focusStarted ??= performance.now()
  stopFocus = paintFocus(contour.value, layers.get(projectFocus.value), view.value, focusStarted)
}
function startFocus() {
  focusStarted = undefined
  updateFocus()
}
function invalidate() {
  if (frame) return
  stopFocus?.()
  stopFocus = undefined
  frame = requestAnimationFrame(() => {
    frame = 0
    if (!canvas.value || !width.value || !height.value || !props.plan.halls.length) return
    layers = layered.value ? new Map() : undefined
    noteHits = paintMap(canvas.value, {
      plan: props.plan, mode: props.mode, dark: dark.value, view: view.value, occupied: props.occupied, highlight: editHighlight.value,
      selected: selected.value, preview: preview.value, gap: gap.value, erase: erasing.value, active: active.value,
      focus: focus.value && keyOf(focus.value), move: moving.value, tools: tools.value, tool: currentTool.value, scroll: scroll.value,
    }, layers) ?? []
    updateFocus()
  })
}
function updateScroll() {
  if (viewport.value) scroll.value = { x: viewport.value.scrollLeft, y: viewport.value.scrollTop }
  invalidate()
}
function measure() {
  if (board.value) {
    const { clientWidth: width, clientHeight: height } = board.value
    if (width !== boardSize.value.width || height !== boardSize.value.height) boardSize.value = { width, height }
  }
  if (!viewport.value) return
  if (width.value === viewport.value.clientWidth && height.value === viewport.value.clientHeight) return
  width.value = viewport.value.clientWidth
  height.value = viewport.value.clientHeight
  updateScroll()
}
onMounted(() => {
  measure()
  if (typeof ResizeObserver !== 'undefined') {
    observer = new ResizeObserver(measure)
    observer.observe(viewport.value!)
    observer.observe(board.value!)
  }
  theme = new MutationObserver(() => {
    dark.value = document.documentElement.dataset.pdmColorScheme === 'dark'
    invalidate()
  })
  theme.observe(document.documentElement, { attributes: true, attributeFilter: ['style', 'class', 'data-pdm-color-scheme'] })
  window.addEventListener('resize', measure)
  reducedMotion?.addEventListener('change', startFocus)
})
onBeforeUnmount(() => {
  if (frame) cancelAnimationFrame(frame)
  stopFocus?.()
  reducedMotion?.removeEventListener('change', startFocus)
  observer?.disconnect()
  theme?.disconnect()
  window.removeEventListener('resize', measure)
})
watch([view, gap, active, selected, preview, moving, focus, currentTool, erasing, editHighlight, layered, () => props.occupied], invalidate)
watch([projectFocus, () => props.animateFocus], startFocus, { flush: 'post', immediate: true })
watch([() => props.plan, () => props.mode, () => props.action, () => props.disabled, tool], () => {
  cancel()
  focus.value = undefined
  if (!props.plan.halls.some(h => h.id === active.value)) active.value = props.plan.halls[0]?.id ?? ''
  if (owner.value && !props.plan.halls.some(h => h.id === owner.value)) owner.value = ''
  if (!tools.value.has(tool.value) && !['erase-cell', 'erase-edge', annotationTool].includes(tool.value)) tool.value = 'pier'
})
function cancel() {
  const pointer = drag?.pointer
  drag = undefined
  if (pointer != null && canvas.value?.hasPointerCapture?.(pointer)) canvas.value.releasePointerCapture(pointer)
  moving.value = undefined
  preview.value = new Set()
  hint.value = ''
}
function coords(e: MouseEvent) {
  const rect = canvas.value!.getBoundingClientRect()
  return { x: e.clientX - rect.left + scroll.value.x, y: e.clientY - rect.top + scroll.value.y }
}
async function setZoom(value: number, e?: WheelEvent) {
  if (drag || !viewport.value) return
  const next = Math.min(12, Math.max(1, value))
  if (next === zoom.value) return
  const center = e ? coords(e) : { x: width.value / 2 + scroll.value.x, y: height.value / 2 + scroll.value.y }
  const delta = next / zoom.value - 1
  const x = scroll.value.x + center.x * delta, y = scroll.value.y + center.y * delta
  zoom.value = next
  await nextTick()
  if (viewport.value) {
    viewport.value.scrollLeft = x
    viewport.value.scrollTop = y
    updateScroll()
  }
}
function zoomWheel(e: WheelEvent) {
  if (!e.ctrlKey) return
  e.preventDefault()
  void setZoom(zoom.value * (e.deltaY < 0 ? 1.2 : 1 / 1.2), e)
}
function change(plan: WorkshopPlan) {
  if (props.disabled || !editablePlan.value) return
  message.value = ''
  emit('update:plan', plan)
}
function writeNote(original: WorkshopAnnotation | undefined, next?: WorkshopAnnotation) {
  if (props.disabled || !annotating.value) return
  const annotations = [...(props.plan.annotations ?? [])]
  if (original) {
    const index = annotations.indexOf(original)
    if (index < 0) return
    if (next) annotations[index] = next
    else annotations.splice(index, 1)
  } else if (next) annotations.push(next)
  const plan = { ...props.plan, annotations }
  message.value = validatePlan(plan)
  if (!message.value) change(plan)
}

async function editNote(note: WorkshopAnnotation) {
  if (props.disabled || !annotating.value) return
  const plan = props.plan
  const original = plan.annotations?.find(n => n.hallId === note.hallId && n.x === note.x && n.y === note.y)
  const title = original ? '编辑文字注释' : '添加文字注释'
  const response = await ElMessageBox.prompt('输入区块名称或说明，确认后点击「保存布局」生效。', title, {
    inputPlaceholder: '例如 装配区', inputValue: original?.text ?? '',
    confirmButtonText: '确认', cancelButtonText: '取消', closeOnClickModal: false,
    inputValidator: (text: string) => annotationError(text?.trim() ?? '') || true,
  }).catch(() => null)
  if (!response || props.plan !== plan || !annotating.value) return
  const text = response.value.trim()
  if (original?.text !== text) writeNote(original, { ...note, text })
}

function reposition(hall: WorkshopHall) {
  const plan = { ...props.plan, halls: props.plan.halls.map(h => h.id === hall.id ? hall : h) }
  message.value = validatePlan(plan)
  if (!message.value) change(plan)
}
function facilityKeys(a: GridHit, b: GridHit) {
  if (placement.value === 'cell') return rectangleKeys(a, b)
  return edgeKeys(props.plan, edges.value, owner.value, placement.value === 'point', a, b)
}
function place(keys: string[]) {
  const facilities = { ...props.plan.facilities }
  let skipped = 0, changes = 0
  for (const key of keys) {
    if (!key.includes(':') && props.occupied.has(key)) { skipped++; continue }
    const old = facilities[key]
    if (erasing.value || (placement.value === 'point' && old === tool.value)) {
      if (old) { delete facilities[key]; changes++ }
    } else if (old !== tool.value && currentTool.value) {
      if (old && !(old === 'wall' && tool.value === 'gate' || old === 'gate' && tool.value === 'wall')) {
        skipped++
      } else {
        facilities[key] = tool.value
        changes++
      }
    }
  }
  const next = { ...props.plan, facilities }
  if (changes && placement.value === 'line' && !erasing.value && overlappingEdges(next)) {
    message.value = '边线与已有设施部分重叠，请先调整车间位置或擦除已有线段。'
    return
  }
  if (changes) change(next)
  if (skipped) message.value = '已跳过 ' + skipped + ' 处已有项目或设施的位置。'
  else if (changes && keys[0]?.includes(':') && !erasing.value && facilities[keys[0]]) {
    const h = props.plan.halls.find(t => t.id === splitKey(keys[0]).id)
    if (h) hint.value = '起点设施归属' + h.name
  }
}
function down(e: PointerEvent) {
  if (drag || props.disabled || (e.button !== 0 && e.button !== 1)) return
  const start = coords(e)
  const state: Gesture = { pointer: e.pointerId, start, stroke: new Set() }
  if (e.button === 1 || (e.altKey && zoom.value > 1)) state.pan = scroll.value
  else if (props.mode === 'arrange') {
    const box = view.value.boxes.find(b => start.x >= b.x && start.x <= b.x + b.w && start.y >= b.y && start.y <= b.y + b.h)
      ?? view.value.boxes.find(b => start.x >= b.x && start.x <= b.x + b.w && start.y >= b.y - 32 && start.y < b.y)
    if (!box) return
    state.hall = box.hall
    active.value = box.hall.id
  } else {
    if (props.mode === 'sizes') return
    const hit = gridHit(view.value, start, undefined, isFacility.value ? 5 : 0)
    if (!hit) return
    if (annotating.value) state.note = noteAt(start)
    state.hit = hit
    state.last = hit
  }
  drag = state
  message.value = ''
  focus.value = undefined
  canvas.value?.setPointerCapture?.(e.pointerId)
  move(e)
}
function hover(hit: GridHit | null) {
  if (!hit) { hint.value = ''; if (preview.value.size) preview.value = new Set(); return }
  const h = props.plan.halls.find(t => t.id === hit.id)
  const key = keyOf(hit)
  const title = props.occupied.get(key)?.label ?? tools.value.get(props.plan.facilities[key])?.name ?? '空闲'
  hint.value = h?.name + ' · 第 ' + (hit.x + 1) + ' 列，第 ' + (hit.y + 1) + ' 行 · ' + title
  if (isFacility.value && placement.value !== 'cell') {
    const keys = facilityKeys(hit, hit)
    if (!preview.value.has(keys[0])) preview.value = new Set(keys)
    const existing = tools.value.get(props.plan.facilities[keys[0]])
    const name = keys[0] && props.plan.halls.find(t => t.id === splitKey(keys[0]).id)?.name
    if (name) hint.value = name + ' · ' + (existing?.name ?? currentTool.value?.name ?? '格边')
  }
}
function move(e: PointerEvent) {
  if (props.disabled || (drag && drag.pointer !== e.pointerId)) return
  const at = coords(e)
  if (!drag) {
    hover(gridHit(view.value, at, undefined, isFacility.value ? 5 : 0))
    const note = noteAt(at)
    if (note) hint.value = note.text
    return
  }
  const { hall, start, hit, pan } = drag
  if (pan && viewport.value) {
    viewport.value.scrollLeft = start.x - (at.x - scroll.value.x)
    viewport.value.scrollTop = start.y - (at.y - scroll.value.y)
    return
  }
  if (hall) {
    const next = Math.hypot(at.x - start.x, at.y - start.y) < 3
      ? hall : snappedHall(props.plan, hall, at.x - start.x, at.y - start.y, view.value.scale)
    moving.value = { hall: next, blocked: !!collide(props.plan.halls, next) }
    hint.value = next.name + ' · 横向 ' + next.x + ' m，纵向 ' + next.y + ' m'
    return
  }
  if (!hit) return
  const end = gridHit(view.value, at, isMovingProject.value ? undefined : hit.id)
  if (!end) { preview.value = new Set(); drag.last = undefined; return }
  if (drag.note) {
    preview.value = new Set([keyOf(end)])
    hint.value = '移动注释「' + drag.note.text + '」'
  } else if (isBrush.value) {
    appendStroke(drag.stroke, drag.last ?? hit, end)
    preview.value = new Set(drag.stroke)
  } else if (isFacility.value) preview.value = new Set(facilityKeys(hit, end))
  else if (isMovingProject.value || props.mode === 'view') preview.value = new Set([keyOf(end)])
  else preview.value = new Set(rectangleKeys(hit, end))
  drag.last = end
  if (props.mode === 'assign') hint.value = '本次划选 ' + preview.value.size + ' 格'
}
function up(e: PointerEvent) {
  if (!drag || drag.pointer !== e.pointerId || props.disabled) return
  move(e)
  const { hall, hit, last, pan, note } = drag
  const destination = moving.value?.hall, keys = [...preview.value]
  cancel()
  if (pan) return
  if (hall && destination) {
    if (hall.x !== destination.x || hall.y !== destination.y) reposition(destination)
    return
  }
  if (!hit || !last || !keys.length) return
  if (annotating.value) {
    if (note && keyOf(hit) !== keyOf(last)) writeNote(note, { ...note, ...annotationCenter(last, last) })
    else void editNote(note ?? { ...annotationCenter(hit, last), text: '' })
    return
  }
  if (isFacility.value) { place(keys); return }
  const client = { x: e.clientX, y: e.clientY }
  if (props.mode === 'view') emit('pick', [keyOf(hit)], 'click', client)
  else if (isMovingProject.value && keyOf(hit) !== keyOf(last)) emit('pick', [keyOf(hit), keyOf(last)], 'box', client)
  else emit('pick', keys, keys.length === 1 ? 'click' : isBrush.value ? 'stroke' : 'box', client)
}
function context(e: MouseEvent) {
  if (props.disabled || editablePlan.value) return
  cancel()
  const p = gridHit(view.value, coords(e))
  if (p) emit('pick', [keyOf(p)], 'context', { x: e.clientX, y: e.clientY })
}
function keydown(e: KeyboardEvent) {
  if (e.key === 'Escape') { cancel(); focus.value = undefined; return }
  if (props.disabled || drag || props.mode === 'sizes') return
  if (!['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', ' ', 'Enter'].includes(e.key)) return
  e.preventDefault()
  const dx = Number(e.key === 'ArrowRight') - Number(e.key === 'ArrowLeft')
  const dy = Number(e.key === 'ArrowDown') - Number(e.key === 'ArrowUp')
  if (props.mode === 'arrange') {
    const hall = props.plan.halls.find(h => h.id === active.value)
    if (hall && (dx || dy)) reposition({ ...hall, x: metres(hall.x + dx * props.plan.cellWidth), y: metres(hall.y + dy * props.plan.cellHeight) })
    return
  }
  const boxes = view.value.boxes
  let box = boxes.find(b => b.hall.id === focus.value?.id) ?? boxes[0]
  let x = (focus.value?.x ?? 0) + dx
  if (x < 0 || x >= box.cols) {
    const index = boxes.indexOf(box) + dx
    if (boxes[index]) { box = boxes[index]; x = dx < 0 ? box.cols - 1 : 0 }
  }
  x = Math.max(0, Math.min(box.cols - 1, x))
  const y = Math.max(0, Math.min(box.rows - 1, (focus.value?.y ?? 0) + dy))
  const p: GridHit = { id: box.hall.id, x, y, bx: x, by: y, direction: 'v' }
  focus.value = p
  hover(p)
  if (!dx && !dy) {
    if (annotating.value) void editNote({ ...annotationCenter(p, p), text: '' })
    else if (isFacility.value) place(facilityKeys(p, p))
    else emit('pick', [keyOf(p)], 'click')
  }
}
</script>

<template>
  <div ref="board" class="workshop-map" :style="displayScale > 1 ? { '--wm-scale': displayScale } : undefined" :class="{ 'is-fullscreen': fullscreen, 'is-dark': dark }">
    <div class="wm-columns" :class="{ 'wm-tv': displayScale > 1 }">
      <section class="wm-card wm-drawing">
        <header class="wm-line">
          <span class="wm-name"><strong>车间平面图</strong><small>{{ count.toLocaleString('zh-CN') }} 格 · {{ totalArea.toLocaleString('zh-CN') }} m²</small></span>
          <slot name="toolbar" />
        </header>
        <div ref="viewport" class="wm-viewport" :class="{ 'is-moving': mode === 'arrange' }" @scroll="updateScroll" @wheel="zoomWheel">
          <div :style="{ width: zoom * 100 + '%', height: zoom * 100 + '%' }">
            <div class="wm-stage" :style="{ width: width + 'px', height: height + 'px' }">
              <canvas ref="canvas" tabindex="0" :aria-label="mode === 'arrange' ? '车间布局，可拖动或用方向键移动当前车间' : '车间平面图，方向键移动，空格选中单格'"
                :style="{ cursor: disabled ? 'wait' : moving ? 'grabbing' : mode === 'arrange' ? 'grab' : mode === 'sizes' ? 'default' : 'crosshair' }"
                @pointerdown="down" @pointermove="move" @pointerup="up" @pointercancel="cancel" @lostpointercapture="drag && cancel()"
                @pointerleave="!drag && hover(null)" @contextmenu.prevent="context" @keydown="keydown" @blur="cancel" />
              <canvas v-if="layered" ref="contour" aria-hidden="true" class="wm-layer" />
            </div>
          </div>
        </div>
        <footer class="wm-line wm-bottom">
          <div class="wm-key">
            <div class="wm-legend" :class="{ 'is-covered': hint }">
              <span><i class="wm-chip wm-empty"></i>空闲</span>
              <span v-if="mode === 'assign'"><i class="wm-chip wm-selected"></i>已选</span>
              <span v-for="t in legend" :key="t.id"><i class="wm-chip" v-bind="facilityChip(t)"></i>{{ t.name }}</span>
            </div>
            <span v-if="hint" class="wm-hover" :title="hint">{{ hint }}</span>
          </div>
          <div class="wm-actions" title="Ctrl + 滚轮缩放，按住 Alt 拖动平移">
            <label>格间距 <input v-model.number="gap" type="range" min="1" max="5" step="1"> {{ gap }} px</label>
            <button type="button" aria-label="缩小" title="缩小" :disabled="zoom <= 1" @click="setZoom(zoom / 1.25)"><Minus :size="14" /></button>
            <span>{{ Math.round(zoom * 100) }}%</span>
            <button type="button" aria-label="放大" title="放大" :disabled="zoom >= 12" @click="setZoom(zoom * 1.25)"><Plus :size="14" /></button>
            <button type="button" aria-label="适合窗口" title="适合窗口" @click="setZoom(1)"><Scan :size="14" /></button>
          </div>
        </footer>
      </section>
      <aside class="wm-side" :class="{ 'wm-facility-side': isFacility, 'wm-status-side': mode === 'view' }">
        <slot name="sideHeader" />
        <div v-if="message" class="wm-error" role="alert">{{ message }} <button type="button" @click="message = ''">关闭</button></div>
        <WorkshopTools v-if="editablePlan" v-model:active="active" v-model:tool="tool" v-model:owner="owner"
          :plan="plan" :mode="mode" :disabled="disabled" :occupied="occupied" :tools="tools" :moving="moving" :dark="dark"
          @edit-note="editNote" @remove-note="writeNote($event)" @change="change" @notice="message = $event" />
        <slot v-else />
      </aside>
    </div>
  </div>
</template>

<style scoped>
.workshop-map { flex: 1 1 auto; min-height: 390px; min-width: 0; container-type: inline-size; font: var(--pdm-font-size-body)/1.5 var(--pdm-font-ui); color: var(--pdm-text); font-variant-numeric: tabular-nums; }
.wm-columns { height: 100%; min-height: 390px; display: grid; grid-template-rows: minmax(0, 1fr); grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; min-width: 0; }
.wm-drawing, .wm-side { min-width: 0; min-height: 0; display: grid; grid-template-columns: minmax(0, 1fr); }
.wm-drawing { gap: 6px; grid-template-rows: auto minmax(0, 1fr) auto; }
.wm-facility-side { container: wm-facility-side / inline-size; }
.wm-side { align-content: start; grid-auto-rows: max-content; gap: 10px; overflow: auto; overscroll-behavior: contain; scrollbar-width: thin; border-radius: var(--pdm-stat-card-radius); }
@container (min-width: 675px) { .wm-side.wm-status-side { display: flex; flex-direction: column; } }
.workshop-map .wm-columns :deep(.wm-card) { min-width: 0; padding: 16px; background: var(--pdm-surface); border: none; border-radius: var(--pdm-stat-card-radius) !important; box-shadow: var(--pdm-stat-card-shadow) !important; }
.wm-drawing strong, .wm-side :deep(.wm-card strong) { font-size: var(--pdm-font-size-heading); }
.wm-drawing small, .wm-side :deep(.wm-card small) { color: var(--pdm-text-soft); font-size: var(--pdm-font-size-caption); }
.wm-line, .wm-side :deep(.wm-line), .wm-actions, .wm-actions label, .wm-legend, .wm-legend span, .wm-name { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; }
.wm-line, .wm-side :deep(.wm-line) { justify-content: space-between; }
.wm-name { flex: 1 1 85px; white-space: nowrap; }
.wm-actions { gap: 5px; }
.wm-actions label { margin-right: 8px; }
.wm-actions input[type="range"] { width: 65px; accent-color: var(--pdm-theme-accent); cursor: pointer; }
.wm-actions button { width: 28px; height: 28px; display: inline-grid; place-items: center; border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 999px; color: var(--pdm-text); background: var(--pdm-surface); }
.wm-actions button:disabled { opacity: .5; cursor: default; }
.wm-actions button:hover:not(:disabled) { color: var(--pdm-link); background: var(--pdm-theme-accent-soft); }
.wm-viewport { min-height: 0; overflow: auto; border-radius: 10px; }
.wm-viewport.is-moving { background: radial-gradient(var(--pdm-border-soft) 1px, transparent 1px) 0 0 / 14px 14px var(--pdm-nav-bg); }
.wm-stage { position: sticky; top: 0; left: 0; contain: strict; }
.wm-stage canvas[tabindex] { width: 100%; height: 100%; display: block; touch-action: none; user-select: none; }
.wm-layer { position: absolute; pointer-events: none; }
.wm-viewport canvas:focus-visible { outline: 2px solid var(--pdm-theme-accent); outline-offset: -2px; }
.wm-bottom { padding-top: 6px; border-top: 1px solid var(--pdm-container-border, var(--pdm-border)); }
.wm-key { position: relative; flex: 1 1 160px; min-width: 0; }
.wm-legend { column-gap: 12px; max-height: 47px; overflow: auto; }
.wm-legend.is-covered { visibility: hidden; }
.wm-hover { position: absolute; inset: 50% 0 auto; transform: translateY(-50%); overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
.wm-key { font-size: var(--pdm-font-size-caption); color: var(--pdm-text-soft); overflow-wrap: anywhere; }
.wm-legend span { gap: 5px; }
.wm-error { padding: 8px 12px; background: var(--pdm-danger-soft); color: var(--pdm-danger); border-radius: 8px; overflow-wrap: anywhere; }
.workshop-map :deep(.wm-chip) { flex: none; display: inline-block; width: 12px; height: 12px; border-radius: 3px; background: var(--swatch); }
.wm-empty { --swatch: #e5e8ed; }
.wm-selected { --swatch: #2863e9; }
.is-dark .wm-empty { --swatch: #40454b; }
.is-dark .wm-selected { --swatch: #679dff; }
.workshop-map :deep(.wm-chip[data-kind="line"]) { height: 4px; width: 14px; border-radius: 1px; }
.workshop-map :deep(.wm-chip[data-appearance="gate"]) { height: 8px; border-inline: 2px solid var(--swatch); background: linear-gradient(var(--swatch),var(--swatch)) center / 100% 2px no-repeat; }
.workshop-map :deep(.wm-chip[data-appearance="dashed"]) { background: repeating-linear-gradient(90deg, var(--swatch) 0 4px, transparent 4px 6px); }
.workshop-map :deep(.wm-chip[data-appearance="double"]) { height: 6px; border-block: 2px solid var(--swatch); background: transparent; }
.workshop-map :deep(.wm-chip[data-appearance="pier"]) { border-radius: 1px; box-shadow: inset 0 0 0 2px var(--swatch), inset 0 0 0 4px var(--ink); }
.workshop-map :deep(.wm-chip[data-appearance="circle"]) { border-radius: 50%; }
.workshop-map :deep(.wm-chip[data-appearance="square"]) { border-radius: 0; }
.workshop-map :deep(.wm-chip[data-appearance="hatch"]) { background: repeating-linear-gradient(135deg, var(--swatch) 0 3px, var(--ink) 3px 4.5px); }
.workshop-map :deep(.wm-chip[data-appearance="ring"]) { background: radial-gradient(circle, var(--swatch) 0 2px, var(--ink) 2px 3.5px, var(--swatch) 3.5px); }
.workshop-map :deep(.wm-chip[data-appearance="bar"]) { background: linear-gradient(var(--ink),var(--ink)) center / 65% 2px no-repeat var(--swatch); }
.workshop-map :deep(.wm-chip[data-appearance="frame"]) { box-shadow: inset 0 0 0 2px var(--swatch), inset 0 0 0 3px var(--ink); }
/* Scale DOM controls as a unit. Canvas uses the unscaled viewport for crisp rendering. */
.wm-tv { gap:calc(10px * var(--wm-scale)); }
.wm-tv .wm-drawing { padding:calc(16px * var(--wm-scale)); gap:calc(6px * var(--wm-scale)); }
.wm-tv .wm-side, .wm-tv .wm-drawing > .wm-line { zoom:var(--wm-scale); }
.wm-tv .wm-side :deep(.ws-title small), .wm-tv .wm-side :deep(.ws-heading small) {
  font-size:1.12em; color:var(--pdm-text);
}
.wm-tv .wm-side :deep(.ws-fields > span) { font-weight:600; }
.wm-tv .wm-side :deep(.ws-fields small) { font-weight:400; }
.wm-tv .wm-side :deep(.ws-empty) { padding:38px 12px; font-size:1.15em; }
.wm-tv .wm-side :deep(.ws-record > small:only-of-type) { line-height:1.45; }
@container (max-width: 890px) {
  .workshop-map .wm-columns :deep(.wm-card) { padding: 12px; }
  .wm-actions input[type="range"] { width: 48px; }
  .wm-actions label { margin-right: 0; gap: 5px; }
}
@container (max-width: 674px) {
  .wm-columns { height: auto; grid-template-columns: minmax(0, 1fr); grid-template-rows: auto auto; }
  .wm-drawing { grid-template-rows: auto auto auto; }
  .wm-viewport { height: clamp(325px, 122cqw, 610px); }
  .wm-side { overflow: visible; }
}
</style>
