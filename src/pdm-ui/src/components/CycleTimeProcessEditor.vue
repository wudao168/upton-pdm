<script setup lang="ts">
import { ElMessageBox } from 'element-plus'
import { ChevronDown } from '@lucide/vue'
import { computed, nextTick, onBeforeUnmount, reactive, ref, shallowRef, useId, watch } from 'vue'
import type { CycleTimeConfig, CycleTimeStep } from '../designTools/cycleTimeEngine.js'
import { makeBlankStep, stepModuleNames } from '../designTools/cycleTimeScheme'

const props = defineProps<{
  config: CycleTimeConfig
  invalidStepIds?: ReadonlySet<string>
}>()
const emit = defineEmits<{ change: [] }>()

const minimumTableWidth = 900
const moduleSeparator = '、'
const modulePresets = new Set([
  '操作者1', '操作者2',
  '工装1', '工装2', '工装3',
  '机器人1', '机器人2', '机器人3',
  '托盘1', '托盘2',
  '仪器1', '仪器2',
])
const columns = [
  ['操作', 'Actions', '150px'],
  ['序号', 'No.', '5%'],
  ['工序名称', 'Step', '22%'],
  ['模块或设备', 'Modules or equipment', '18%', 'cte-module-heading'],
  ['时长 (s)', 'Duration', '9%'],
  ['前置步骤', 'Predecessors', '18%'],
  ['交接方式', 'Handoff', '17%'],
]
const icons = {
  up: 'M12 19V5m-6 6 6-6 6 6',
  down: 'M12 5v14m-6-6 6 6 6-6',
  insert: 'M12 4v16M4 12h16',
  copy: 'M8 8h12v12H8z M16 5V3H3v13h2',
  remove: 'M3 6h18M9 6V3h6v3M6 6l1 15h10l1-15M10 10v7m4-7v7',
}

const root = ref<HTMLElement>()
const picker = ref<HTMLElement>()
const searchInput = ref<HTMLInputElement>()
const moduleInput = ref<HTMLInputElement>()
const dragId = ref('')
const dragOverId = ref('')
const query = ref('')
const newModule = ref('')
const bufferListId = useId()
const pickerId = useId()
const moduleDrafts = reactive(new Map<string, string>())
const openHandoffs = reactive(new Map<string, boolean>())
const picked = shallowRef<{ step: CycleTimeStep; type: 'predecessors' | 'modules'; anchor: HTMLElement }>()
let numberSeed = 0
let observer: ResizeObserver | undefined

const steps = computed(() => props.config.steps)
const byId = computed(() => new Map(steps.value.map(step => [step.id, step])))
const successors = computed(() => {
  const map = new Map<string, CycleTimeStep[]>()
  for (const step of steps.value) {
    for (const predecessor of new Set(step.preds)) {
      if (predecessor === step.id) continue
      const list = map.get(predecessor)
      if (list) list.push(step)
      else map.set(predecessor, [step])
    }
  }
  return map
})
const modules = computed(() => [...new Set([...steps.value.flatMap(stepModuleNames), ...props.config.resources])])
const moduleOptions = computed(() => [...new Set([...modulePresets, ...modules.value])])
const buffers = computed(() => [...new Set(steps.value.map(step => step.buffer.trim()).filter(Boolean))])
const title = computed(() => picked.value?.type === 'modules' ? '选择模块 / Select modules' : '前置步骤 / Predecessors')
const predecessorOptions = computed(() => {
  const step = picked.value?.step
  if (!step) return []
  const matches = query.value.toLocaleLowerCase().trim()
  const ids = [
    ...steps.value.filter(candidate => candidate.id !== step.id || step.preds.includes(step.id)).map(candidate => candidate.id),
    ...step.preds.filter(id => !byId.value.has(id)),
  ]
  // Keep imported missing references available for removal.
  return ids.map(id => ({ id, name: nameOf(id) })).filter(option => !matches || option.name.toLocaleLowerCase().includes(matches))
})

function nameOf(id: string) {
  const step = byId.value.get(id)
  return step ? step.name || '未命名 / Untitled' : `${id} (?)`
}

function predecessorLabel(step: CycleTimeStep) {
  return step.preds.length ? step.preds.map(nameOf).join('、') : '无 / None'
}

function targetSteps(step: CycleTimeStep) {
  return successors.value.get(step.id) ?? []
}

function handoffSummary(step: CycleTimeStep) {
  const destination = step.target ? nameOf(step.target) : '选择后续 / Target'
  return step.handoff === 'buffer' ? `${step.buffer || '缓存位'} → ${destination}` : `→ ${destination}`
}

function handoffOpen(step: CycleTimeStep) {
  return openHandoffs.get(step.id) ?? (!step.target || step.handoff === 'buffer' && !step.buffer)
}

function recordHandoffOpen(step: CycleTimeStep, event: Event) {
  openHandoffs.set(step.id, (event.target as HTMLDetailsElement).open)
}

function fieldValue(event: Event) {
  return (event.target as HTMLInputElement | HTMLSelectElement).value
}

function updateText(step: CycleTimeStep, field: 'name' | 'buffer' | 'target', event: Event) {
  step[field] = fieldValue(event)
  emit('change')
}

function updateDuration(step: CycleTimeStep, event: Event) {
  const input = event.target as HTMLInputElement
  step.duration = input.value === '' ? '' : input.valueAsNumber
  emit('change')
}

function updateHandoff(step: CycleTimeStep, event: Event) {
  openHandoffs.delete(step.id)
  step.handoff = fieldValue(event)
  if (step.handoff !== 'buffer') step.buffer = ''
  if (step.handoff === 'none') step.target = ''
  else if (!step.target) {
    const targets = targetSteps(step)
    if (targets.length === 1) step.target = targets[0].id
  }
  emit('change')
}

function uniqueId() {
  let id: string
  do {
    id = `step-${++numberSeed}-${Date.now().toString(36)}`
  } while (byId.value.has(id))
  return id
}

function addStep(index = steps.value.length) {
  const previous = steps.value[index - 1]
  const step = makeBlankStep(uniqueId(), previous ? [previous.id] : [])
  closePicker()
  steps.value.splice(index, 0, step)
  emit('change')
  void nextTick(() => {
    const input = root.value?.querySelector<HTMLInputElement>(`tr[data-step-id="${CSS.escape(step.id)}"] input[type="text"]`)
    input?.focus()
    input?.select()
  })
}

defineExpose({ addStep })

function moveStep(from: number, to: number) {
  if (from < 0 || to < 0 || to >= steps.value.length || from === to) return
  closePicker()
  const [step] = steps.value.splice(from, 1)
  steps.value.splice(to, 0, step)
  emit('change')
}

function duplicateStep(step: CycleTimeStep) {
  const resources = stepModuleNames(step)
  const copy = {
    ...step,
    id: uniqueId(),
    name: `${step.name || '工序'} 副本`,
    resources,
    resource: resources[0] ?? '',
    preds: [...step.preds],
    sync: '',
    handoff: 'none',
    target: '',
    buffer: '',
  }
  closePicker()
  steps.value.splice(steps.value.indexOf(step) + 1, 0, copy)
  emit('change')
}

function findDependents(step: CycleTimeStep) {
  return steps.value.filter(other => other.id !== step.id && (other.preds.includes(step.id) || other.target === step.id))
}

async function removeStep(step: CycleTimeStep) {
  const config = props.config
  const dependents = findDependents(step)
  const description = dependents.length ? ` 同时清除以下工序中指向该工序的关系：${dependents.map(other => nameOf(other.id)).join('、')}。` : ''
  closePicker()
  try {
    await ElMessageBox.confirm(`删除工序“${nameOf(step.id)}”？${description}`, '删除工序', {
      type: 'warning',
      confirmButtonText: '删除',
      cancelButtonText: '取消',
    })
  } catch {
    return
  }
  if (props.config !== config) return
  const index = steps.value.indexOf(step)
  if (index < 0) return
  openHandoffs.delete(step.id)
  moduleDrafts.delete(step.id)
  for (const other of findDependents(step)) {
    other.preds = other.preds.filter(id => id !== step.id)
    if (other.target !== step.id) continue
    other.target = ''
    other.handoff = 'none'
    other.buffer = ''
  }
  steps.value.splice(index, 1)
  emit('change')
}

function startDrag(event: DragEvent, step: CycleTimeStep) {
  if (!event.dataTransfer) return
  closePicker()
  dragId.value = step.id
  event.dataTransfer.effectAllowed = 'move'
  event.dataTransfer.setData('text/plain', step.id)
  const row = (event.currentTarget as HTMLElement).closest('tr')
  if (row) event.dataTransfer.setDragImage(row, 16, 16)
}

function dragOver(event: DragEvent, step: CycleTimeStep) {
  if (!dragId.value || dragId.value === step.id) return
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  dragOverId.value = step.id
}

function dragLeave(event: DragEvent, step: CycleTimeStep) {
  const row = event.currentTarget as HTMLElement
  if (dragOverId.value === step.id && (!event.relatedTarget || !row.contains(event.relatedTarget as Node))) {
    dragOverId.value = ''
  }
}

function endDrag() {
  dragId.value = ''
  dragOverId.value = ''
}

function dropStep(event: DragEvent, index: number) {
  if (!dragId.value) return
  event.preventDefault()
  const from = steps.value.findIndex(step => step.id === dragId.value)
  endDrag()
  moveStep(from, index)
}

function pickerTriggerArea() {
  const anchor = picked.value?.anchor
  return anchor?.closest('.cte-module-entry') ?? anchor
}

function positionPicker() {
  const popup = picker.value
  const anchor = pickerTriggerArea()
  if (!popup || !anchor) return
  const rect = anchor.getBoundingClientRect()
  popup.style.left = `${Math.max(4, Math.min(rect.left, window.innerWidth - popup.offsetWidth - 5))}px`
  const height = popup.offsetHeight
  const top = rect.bottom + height + 5 <= window.innerHeight ? rect.bottom + 3 : Math.min(rect.top - height - 3, window.innerHeight - height - 4)
  popup.style.top = `${Math.max(4, top)}px`
}

function closeOnOutside(event: Event) {
  const target = event.target as Node
  if (!picker.value?.contains(target) && !pickerTriggerArea()?.contains(target)) closePicker()
}

function closeOnEscape(event: KeyboardEvent) {
  if (event.key !== 'Escape') return
  event.preventDefault()
  closePicker(true)
}

function closePicker(restoreFocus = false) {
  const previous = picked.value
  if (!previous) return
  observer?.disconnect()
  observer = undefined
  if (typeof picker.value?.hidePopover === 'function' && picker.value.matches(':popover-open')) picker.value.hidePopover()
  picked.value = undefined
  document.removeEventListener('pointerdown', closeOnOutside, true)
  document.removeEventListener('focusin', closeOnOutside, true)
  document.removeEventListener('keydown', closeOnEscape)
  document.removeEventListener('scroll', positionPicker, true)
  window.removeEventListener('resize', positionPicker)
  if (restoreFocus) previous.anchor.focus({ preventScroll: true })
}

function focusPicker(type: 'predecessors' | 'modules') {
  const initial = type === 'predecessors'
    ? searchInput.value
    : picker.value?.querySelector<HTMLInputElement>('input[type="checkbox"]') ?? moduleInput.value
  initial?.focus({ preventScroll: true })
}

async function openPicker(event: Event, step: CycleTimeStep, type: 'predecessors' | 'modules') {
  const anchor = event.currentTarget as HTMLElement
  const fromInput = anchor instanceof HTMLInputElement
  const keepEditing = fromInput && event.type === 'click'
  const wasOpen = picked.value?.step.id === step.id && picked.value.type === type
  if (wasOpen && fromInput) {
    if (!keepEditing) focusPicker(type)
    return
  }
  closePicker()
  if (wasOpen) return
  query.value = ''
  newModule.value = ''
  const state = { anchor, step, type }
  picked.value = state
  await nextTick()
  const popup = picker.value
  if (picked.value !== state || !popup) return
  if (typeof popup.showPopover === 'function') {
    popup.setAttribute('popover', 'manual')
    popup.showPopover()
  }
  observer = new ResizeObserver(positionPicker)
  observer.observe(popup)
  positionPicker()
  document.addEventListener('pointerdown', closeOnOutside, true)
  document.addEventListener('focusin', closeOnOutside, true)
  document.addEventListener('keydown', closeOnEscape)
  document.addEventListener('scroll', positionPicker, true)
  window.addEventListener('resize', positionPicker)
  if (!keepEditing) focusPicker(type)
}

function setPredecessor(step: CycleTimeStep, id: string, event: Event) {
  const checked = (event.target as HTMLInputElement).checked
  const selected = new Set(step.preds)
  if (checked) selected.add(id)
  else selected.delete(id)
  step.preds = [...selected]
  emit('change')
}

function replaceModules(step: CycleTimeStep, selected: string[]) {
  const previous = stepModuleNames(step)
  if (previous.length === selected.length && previous.every((name, index) => name === selected[index])) return
  // Built-in choices remain available without adding them to the saved module list.
  const savedModules = new Set(props.config.resources)
  for (const name of [...modules.value, ...selected]) {
    if (!modulePresets.has(name)) savedModules.add(name)
  }
  props.config.resources = [...savedModules]
  step.resources = selected
  step.resource = step.resources[0] ?? ''
  emit('change')
}

function setModule(step: CycleTimeStep, name: string, checked: boolean) {
  const selected = new Set(stepModuleNames(step))
  if (checked) selected.add(name)
  else selected.delete(name)
  replaceModules(step, [...selected])
}

function moduleText(step: CycleTimeStep) {
  return moduleDrafts.get(step.id) ?? step.resources.join(moduleSeparator)
}

function updateModuleDraft(step: CycleTimeStep, event: Event) {
  moduleDrafts.set(step.id, fieldValue(event))
}

function commitModuleEntry(step: CycleTimeStep) {
  const draft = moduleDrafts.get(step.id)
  if (draft === undefined) return
  moduleDrafts.delete(step.id)
  const value = draft.trim()
  if (value === step.resources.join(moduleSeparator)) return
  // Prefer a known name as a whole, including names that contain punctuation.
  const parts = moduleOptions.value.includes(value) ? [value] : value.split(value.includes(moduleSeparator) ? moduleSeparator : /[,，;；]/)
  replaceModules(step, stepModuleNames({ resources: parts, resource: '' }))
}

function moduleKeydown(step: CycleTimeStep, event: KeyboardEvent) {
  if (event.isComposing || event.keyCode === 229) return
  if (event.key === 'ArrowDown' && !event.ctrlKey && !event.metaKey && !event.shiftKey) {
    event.preventDefault()
    void openPicker(event, step, 'modules')
  } else if ((event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === 's') commitModuleEntry(step)
}

function moduleEnter(step: CycleTimeStep, event: KeyboardEvent) {
  if (!event.isComposing && event.keyCode !== 229) commitModuleEntry(step)
}

function addModule() {
  const name = newModule.value.trim()
  if (!name || !picked.value) return
  setModule(picked.value.step, name, true)
  newModule.value = ''
  moduleInput.value?.focus()
}

function addModuleOnEnter(event: KeyboardEvent) {
  if (event.isComposing || event.keyCode === 229) return
  event.preventDefault()
  addModule()
}

watch(() => props.config, () => {
  closePicker()
  openHandoffs.clear()
  moduleDrafts.clear()
})
onBeforeUnmount(() => closePicker())
</script>

<template>
  <div ref="root" class="table-wrap editor-host">
    <details class="cte-handoff-guide">
      <summary>交接方式说明 <small>/ Handoff rules</small></summary>
      <dl>
        <dt>普通 <small>/ Normal</small></dt>
        <dd>本工序完成即释放所用模块或设备。后续工序在前置完成、资源可用时开工。</dd>
        <dt>经缓存 <small>/ Buffer</small></dt>
        <dd>本工序完成即释放资源，工件在缓存位等待指定后续工序。缓存按不限容量计算。</dd>
        <dt>直交 <small>/ Direct</small></dt>
        <dd>本工序完成后继续占用所用资源，直到指定后续工序开工并接走工件。等待可能推迟下一循环。</dd>
      </dl>
      <p>经缓存和直交须指定直接后续工序。只有一个直接后续工序时自动选中。</p>
    </details>
    <div class="cte-wrap">
      <table
        aria-label="工序设置 / Operations"
        class="cte-table pdm-fit-columns"
        :data-pdm-min-width="minimumTableWidth"
        :style="{ '--cte-table-min-width': minimumTableWidth + 'px' }"
      >
        <colgroup><col v-for="[label, , width] in columns" :key="label" :style="{ width }"></colgroup>
        <thead>
          <tr>
            <th v-for="[label, english, , headingClass] in columns" :key="label" :class="headingClass" scope="col">{{ label }}<small> / {{ english }}</small></th>
          </tr>
        </thead>
        <tbody>
          <tr
            v-for="(step, index) in steps"
            :key="step.id"
            :data-step-id="step.id"
            :class="{ 'invalid-row': invalidStepIds?.has(step.id), 'cte-dragging': dragId === step.id, 'cte-over': dragOverId === step.id }"
            @dragover="dragOver($event, step)"
            @dragleave="dragLeave($event, step)"
            @drop="dropStep($event, index)"
          >
            <td>
              <div class="cte-order">
                <span class="cte-grip" draggable="true" title="拖动排序 / Drag to reorder" @dragstart="startDrag($event, step)" @dragend="endDrag">⠿</span>
                <button type="button" class="cte-action cte-up" aria-label="上移 / Move up" title="上移 / Move up" :disabled="index === 0" @click="moveStep(index, index - 1)">
                  <svg viewBox="0 0 24 24" aria-hidden="true"><path :d="icons.up" /></svg>
                </button>
                <button type="button" class="cte-action cte-down" aria-label="下移 / Move down" title="下移 / Move down" :disabled="index === steps.length - 1" @click="moveStep(index, index + 1)">
                  <svg viewBox="0 0 24 24" aria-hidden="true"><path :d="icons.down" /></svg>
                </button>
                <button type="button" class="cte-action cte-insert" aria-label="在下方插入工序 / Insert step below" title="在下方插入工序 / Insert step below" @click="addStep(index + 1)">
                  <svg viewBox="0 0 24 24" aria-hidden="true"><path :d="icons.insert" /></svg>
                </button>
                <button type="button" class="cte-action cte-copy" aria-label="复制 / Duplicate" title="复制 / Duplicate" @click="duplicateStep(step)">
                  <svg viewBox="0 0 24 24" aria-hidden="true"><path :d="icons.copy" /></svg>
                </button>
                <button type="button" class="cte-action cte-remove" aria-label="删除 / Delete" title="删除 / Delete" @click="removeStep(step)">
                  <svg viewBox="0 0 24 24" aria-hidden="true"><path :d="icons.remove" /></svg>
                </button>
              </div>
            </td>
            <td><span class="cte-index">{{ String(index + 1).padStart(2, '0') }}</span></td>
            <td>
              <input class="cte-input" type="text" aria-label="工序名称 / Step name" title="工序名称 / Step name" placeholder="输入工序名称" :value="step.name" @input="updateText(step, 'name', $event)">
            </td>
            <td>
              <div class="cte-module-entry">
                <input
                  class="cte-input cte-module-input"
                  type="text"
                  role="combobox"
                  aria-label="模块或设备 / Modules or equipment"
                  aria-haspopup="dialog"
                  :aria-expanded="picked?.step.id === step.id && picked.type === 'modules'"
                  :aria-controls="picked?.step.id === step.id && picked.type === 'modules' ? pickerId : undefined"
                  title="输入模块或设备名称，多个名称可用顿号或逗号分隔"
                  placeholder="输入模块或设备"
                  :value="moduleText(step)"
                  @click="openPicker($event, step, 'modules')"
                  @input="updateModuleDraft(step, $event)"
                  @change="commitModuleEntry(step)"
                  @blur="commitModuleEntry(step)"
                  @keydown="moduleKeydown(step, $event)"
                  @keyup.enter="moduleEnter(step, $event)"
                >
                <button
                  type="button"
                  class="cte-module-picker"
                  aria-label="选择模块 / Select modules"
                  aria-haspopup="dialog"
                  :aria-expanded="picked?.step.id === step.id && picked.type === 'modules'"
                  title="选择模块 / Select modules"
                  @click="openPicker($event, step, 'modules')"
                ><ChevronDown class="cte-picker-chevron" :size="14" aria-hidden="true" /></button>
              </div>
            </td>
            <td>
              <input class="cte-input" type="number" min="0" step="any" aria-label="时长（秒）/ Duration (s)" title="时长（秒）/ Duration (s)" :value="step.duration" @input="updateDuration(step, $event)">
            </td>
            <td>
              <button
                type="button"
                class="cte-preds"
                :class="{ 'cte-empty': !step.preds.length }"
                aria-label="选择前置步骤 / Select predecessors"
                aria-haspopup="dialog"
                :aria-expanded="picked?.step.id === step.id && picked.type === 'predecessors'"
                :title="`前置步骤 / Predecessors · ${predecessorLabel(step)}`"
                @click="openPicker($event, step, 'predecessors')"
              ><span>{{ predecessorLabel(step) }}</span></button>
            </td>
            <td>
              <div class="cte-handoff-choice">
                <select class="cte-choice" aria-label="交接方式 / Handoff" :value="step.handoff || 'none'" @change="updateHandoff(step, $event)">
                  <option value="none">普通 / Normal</option>
                  <option value="buffer">经缓存 / Buffer</option>
                  <option value="direct">直交 / Direct</option>
                </select>
                <ChevronDown class="cte-picker-chevron" :size="14" aria-hidden="true" />
              </div>
              <div v-if="step.handoff === 'buffer' || step.handoff === 'direct'" class="cte-extra">
                <details :key="step.handoff" :open="handoffOpen(step)" @toggle="recordHandoffOpen(step, $event)">
                  <summary :title="`编辑交接 / Edit handoff · ${handoffSummary(step)}`">{{ handoffSummary(step) }}</summary>
                  <select class="cte-choice" aria-label="交接到后续步骤 / Handoff target" title="交接到后续步骤 / Handoff target" :value="step.target" @change="updateText(step, 'target', $event)">
                    <option value="">选择后续 / Target</option>
                    <option v-if="step.target && !targetSteps(step).some(target => target.id === step.target)" :value="step.target">{{ nameOf(step.target) }} · 非直接后续</option>
                    <option v-for="target in targetSteps(step)" :key="target.id" :value="target.id">{{ nameOf(target.id) }}</option>
                  </select>
                  <template v-if="step.handoff === 'buffer'">
                    <input class="cte-input" type="text" aria-label="缓存位名称 / Buffer name" placeholder="缓存位 / Buffer" title="缓存按不限容量计算 / Buffer capacity is assumed unlimited." :value="step.buffer" :list="bufferListId" @input="updateText(step, 'buffer', $event)">
                    <small>不限容量 / Unlimited capacity</small>
                  </template>
                </details>
              </div>
            </td>
          </tr>
          <tr v-if="!steps.length">
            <td class="cte-empty-table" :colspan="columns.length">
              <button type="button" class="cte-empty-add" data-pdm-primary @click="addStep()">添加步骤 / Add step</button>
            </td>
          </tr>
        </tbody>
      </table>
    </div>
    <datalist :id="bufferListId"><option v-for="buffer in buffers" :key="buffer" :value="buffer" /></datalist>

    <div v-if="picked" :id="pickerId" ref="picker" class="cte-options" :class="{ 'cte-module-options': picked.type === 'modules' }" role="dialog" :aria-label="title">
      <div class="cte-opts-head">
        {{ title }}
        <button type="button" class="cte-close" aria-label="关闭 / Close" title="关闭 / Close" @click="closePicker(true)">×</button>
      </div>
      <template v-if="picked.type === 'predecessors'">
        <input ref="searchInput" v-model="query" type="search" class="cte-search" placeholder="查找工序 / Find step" aria-label="查找工序 / Find step">
        <div class="cte-option-list">
          <label v-for="option in predecessorOptions" :key="option.id">
            <input type="checkbox" :checked="picked.step.preds.includes(option.id)" @change="setPredecessor(picked.step, option.id, $event)">
            <span>{{ option.name }}</span>
          </label>
          <p v-if="!predecessorOptions.length">没有可选步骤 / No matching steps</p>
        </div>
      </template>
      <template v-else>
        <div class="cte-option-list cte-module-list">
          <label v-for="name in moduleOptions" :key="name">
            <input type="checkbox" :checked="picked.step.resources.includes(name)" @change="setModule(picked.step, name, ($event.target as HTMLInputElement).checked)">
            <span>{{ name }}</span>
          </label>
        </div>
        <div class="cte-picker-tools">
          <input ref="moduleInput" v-model="newModule" type="text" placeholder="新模块名称 / Module name" aria-label="新模块名称 / Module name" @keydown.enter="addModuleOnEnter">
          <button type="button" :disabled="!newModule.trim()" @click="addModule">添加 / Add</button>
        </div>
      </template>
    </div>
  </div>
</template>

<style scoped>
.cte-wrap{max-width:100%;overflow-x:auto;overscroll-behavior-x:contain}
.cte-table{border-collapse:collapse;width:100%;min-width:var(--cte-table-min-width);color:var(--ink);font:inherit;table-layout:fixed}
.cte-table :is(th,td){text-align:center;vertical-align:middle}
.cte-table thead th{background:var(--subtle);border-block:1px solid var(--border);padding:7px 5px;font-size:12px;line-height:1.4;font-weight:600}
.cte-table thead small{color:var(--muted);font-size:10px;font-weight:400;letter-spacing:.02em;white-space:nowrap}
.cte-module-heading small{display:inline-block}
.cte-table tbody td{border-bottom:1px solid var(--line);padding:4px}
.cte-table tbody tr:hover td{background:var(--subtle)}
.cte-table tr.cte-over td{box-shadow:inset 0 2px var(--accent)}
.cte-table tr.cte-dragging{opacity:.5}
.cte-input,.cte-choice,.cte-preds{box-sizing:border-box;display:block;width:100%;min-width:0;max-width:100%;border:1px solid var(--border);border-radius:4px;background:var(--panel);color:var(--ink);height:31px;padding:4px 6px;font:inherit;font-size:12px;text-align:center}
.cte-choice{text-align-last:center}
.cte-handoff-choice{position:relative}
.cte-handoff-choice .cte-choice{appearance:none;padding-inline:18px}
.cte-handoff-choice .cte-picker-chevron{position:absolute;inset-inline-end:6px;inset-block-start:50%;transform:translateY(-50%)}
.cte-preds:focus-visible,.cte-action:focus-visible,.cte-close:focus-visible,.cte-module-picker:focus-visible,.cte-options input:focus-visible{outline:2px solid var(--accent);outline-offset:1px}
.cte-handoff-guide{margin:0 0 6px;color:var(--muted);font-size:12px}
.cte-handoff-guide summary{width:fit-content;padding:2px 0;cursor:pointer;color:var(--ink);font-weight:600}
.cte-handoff-guide small{color:var(--muted);font-size:inherit;font-weight:450}
.cte-handoff-guide dl{display:grid;grid-template-columns:max-content minmax(0,1fr);gap:4px 12px;margin:4px 0 6px}
.cte-handoff-guide dt{color:var(--ink);font-weight:600}
.cte-handoff-guide dd{margin:0}
.cte-input[type=number]{font-family:ui-monospace,Consolas,monospace;font-variant-numeric:tabular-nums}
.cte-preds{position:relative;cursor:pointer;display:flex;align-items:center;justify-content:center;padding-inline:16px}
.cte-preds span{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.cte-preds::after{position:absolute;inset-inline-end:6px;content:'▾';font-size:9px;color:var(--muted);pointer-events:none}
.cte-preds.cte-empty{color:var(--muted)}
.cte-module-entry{display:grid;grid-template-columns:minmax(0,1fr) auto;align-items:center;gap:2px}
.cte-order{--pdm-control-gap:1px;display:grid;grid-template-columns:max-content;grid-auto-columns:24px;grid-auto-flow:column;align-items:center;justify-content:center;gap:var(--pdm-control-gap)}
.cte-index{color:var(--ink);font:12px/1.15 ui-monospace,Consolas,monospace}
.cte-grip,.cte-action,.cte-close,.cte-module-picker{border:0;background:transparent;color:var(--muted);border-radius:3px;cursor:pointer}
.cte-grip{display:inline-block;vertical-align:middle;cursor:grab;padding:3px 2px;letter-spacing:-1.5px;color:var(--muted);font:16px/1 sans-serif;user-select:none}
.cte-action,.cte-module-picker{display:grid;place-items:center;width:24px;height:24px;min-height:24px;padding:2px}
.cte-action:hover,.cte-close:hover,.cte-module-picker:hover{background:var(--soft);color:var(--accent)}
.cte-action.cte-remove:hover{color:var(--danger)}
.cte-action:disabled{opacity:.25;cursor:default}
.cte-action svg{width:14px;height:14px;stroke:currentColor;fill:none;stroke-width:1.6;stroke-linecap:round;stroke-linejoin:round}
.cte-extra{display:grid;gap:4px;margin-top:4px}
.cte-extra .cte-choice,.cte-extra .cte-input{height:26px;font-size:11px}
.cte-extra details{min-width:0}
.cte-extra summary{overflow:hidden;white-space:nowrap;text-overflow:ellipsis;cursor:pointer;font-size:10px;line-height:15px;color:var(--muted)}
.cte-extra details[open] summary{margin-bottom:4px}
.cte-extra details .cte-input{margin-top:4px}
.cte-options{position:fixed;inset:auto;z-index:10000;box-sizing:border-box;margin:0;padding:0;min-width:215px;max-width:min(330px,95vw);max-height:calc(100vh - 12px);overflow-y:auto;border:1px solid var(--border);background:var(--panel);color:var(--ink);border-radius:6px;box-shadow:0 6px 20px #0002;font:inherit}
.cte-opts-head{display:flex;align-items:center;justify-content:space-between;padding:8px 10px 6px;border-bottom:1px solid var(--line);font-size:12px;font-weight:600}
.cte-close{font-size:18px;line-height:18px;padding:1px 5px}
.cte-search{box-sizing:border-box;width:calc(100% - 16px);margin:6px 8px;padding:5px 7px;border:1px solid var(--border);border-radius:3px;background:var(--panel);color:var(--ink);font-size:12px}
.cte-option-list{overflow-y:auto;max-height:min(240px,45vh);padding:4px}
.cte-option-list label{display:flex;align-items:center;justify-content:flex-start;gap:8px;padding:5px 7px;cursor:pointer;font-size:12px;overflow-wrap:anywhere}
.cte-option-list label:hover{background:var(--subtle)}
.cte-option-list input{flex:none;width:14px;height:14px;accent-color:var(--accent);margin:0}
.cte-option-list p,.cte-empty-table{padding:12px;color:var(--muted);font-size:12px}
.cte-module-options{width:min(360px,95vw);min-width:0;max-width:none}
.cte-module-list{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));align-items:start;gap:2px 4px}
.cte-module-list label{align-items:flex-start;min-width:0;min-height:28px;box-sizing:border-box;padding:6px;gap:6px;border-radius:4px;line-height:16px}
.cte-module-list label:has(:checked){background:var(--soft)}
.cte-module-list input{min-height:0;padding:0;margin-block-start:1px}
.cte-module-list span{min-width:0}
.cte-picker-tools{display:flex;gap:5px;padding:6px 8px}
.cte-picker-tools input{flex:1;width:120px;min-width:0}
.cte-picker-tools input,.cte-picker-tools button{border:1px solid var(--border);background:var(--panel);color:var(--ink);border-radius:4px;font:inherit;font-size:12px;padding:4px 6px}
.cte-picker-tools button{color:var(--accent);cursor:pointer}
.cte-picker-tools button:disabled{opacity:.45;cursor:default}
@media(max-width:1050px){.cte-module-options{width:min(300px,95vw)}.cte-module-list{grid-template-columns:repeat(2,minmax(0,1fr))}}
@media(min-width:1160px){.cte-table thead th:not(.cte-module-heading){white-space:nowrap}}
@media print{.cte-order,.cte-options{display:none!important}.cte-wrap{overflow:visible}.cte-table{min-width:0}}
</style>
