<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import { Pencil, Type, Trash2 } from '@lucide/vue'
import { createClientUuid } from '../clientId'
import { defaultFacility, facilityAppearance, facilityChip, patterns, withFacility } from './facilityStyle'
import { gridSize, maxOffset, maxSide, minSize, metres, resizePlan, splitKey, validatePlan } from './mapGeometry'
import type { HallDrag } from './mapPaint'
import { annotationTool, type WorkshopAnnotation } from './types'
import type { FacilityAppearance, WorkshopPlan, WorkshopMode, WorkshopFacilityType, WorkshopOccupant } from './types'

const props = defineProps<{
  plan: WorkshopPlan
  mode: WorkshopMode
  tools: ReadonlyMap<string, WorkshopFacilityType>
  occupied: ReadonlyMap<string, WorkshopOccupant>
  disabled?: boolean
  dark: boolean
  moving?: HallDrag
}>()
const emit = defineEmits<{
  change: [plan: WorkshopPlan]; notice: [message: string]
  'edit-note': [note: WorkshopAnnotation]; 'remove-note': [note: WorkshopAnnotation]
}>()
const active = defineModel<string>('active', { required: true })
const tool = defineModel<string>('tool', { required: true })
const owner = defineModel<string>('owner', { required: true })
const hall = computed(() => props.plan.halls.find(h => h.id === active.value) ?? props.plan.halls[0])
const hallNames = computed(() => new Map(props.plan.halls.map(h => [h.id, h.name])))
const edit = ref({ ...hall.value })
const sizes = ref({ ...props.plan, halls: props.plan.halls.map(h => ({ ...h })) })
const confirming = ref(false)
const follow = ref(true)
const nameField = ref<HTMLInputElement>()
const editor = ref<WorkshopFacilityType>()
const original = computed(() => editor.value && defaultFacility(editor.value.id, props.dark))
const facilityName = ref<HTMLInputElement>()
const patternOptions = computed(() => editor.value
  ? Object.entries(patterns[editor.value.kind]) as [FacilityAppearance, string][] : [])
const cellTools = computed(() => [...props.tools.values()].filter(t => t.kind === 'cell'))
const edgeTools = computed(() => [...props.tools.values()].filter(t => t.kind !== 'cell'))
const selected = computed(() => props.tools.get(tool.value))
const total = computed(() => props.plan.halls.reduce((sum, h) => sum + h.width * h.height, 0))
const area = (a: number) => metres(a).toLocaleString('zh-CN', { maximumFractionDigits: 4 }) + ' m²'
const measures = computed(() => {
  const amounts = new Map<string, number>()
  for (const [key, kind] of Object.entries(props.plan.facilities)) {
    const length = key.startsWith('v:') ? props.plan.cellHeight : key.startsWith('h:') ? props.plan.cellWidth : 1
    amounts.set(kind, (amounts.get(kind) ?? 0) + length)
  }
  return [...props.tools.values()].map(t => ({ ...t, amount: metres(amounts.get(t.id) ?? 0), unit: t.kind === 'cell' ? '格' : t.kind === 'line' ? 'm' : t.id === 'pier' ? '根' : '处' }))
})
const hint = computed(() => {
  if (tool.value === 'erase-edge') return '点击或沿格边拖动，擦除线段。用原点位工具再次点击，可移除立柱或点位。'
  if (tool.value === 'erase-cell') return '点击或框选要移除的占格设施，不会释放项目占用。'
  if (selected.value?.kind === 'point') return '在车间分隔线或墙边点击，自动吸附到最近的格点。再次点选可移除。'
  if (selected.value?.kind === 'line') return '点击格边或沿格边拖动。选择大门后可在墙上留出门洞。'
  return '点选或框选空闲格布置设施。重复框选可追加，自动跳过项目占用。'
})

watch([hall, () => props.mode], () => {
  edit.value = { ...hall.value }
  confirming.value = false
  editor.value = undefined
})
watch([() => props.plan, () => props.mode], () => {
  sizes.value = { ...props.plan, halls: props.plan.halls.map(h => ({ ...h })) }
})
watch(() => props.moving, state => {
  if (state) edit.value = { ...state.hall }
  else edit.value = { ...hall.value }
})

function update(plan: WorkshopPlan) {
  if (props.disabled) return false
  const reason = validatePlan(plan)
  if (reason) { emit('notice', reason); return false }
  confirming.value = false
  emit('change', plan)
  return true
}
async function addHall() {
  const list = props.plan.halls
  let number = list.length + 1
  while (list.some(h => h.name === number + ' 号车间')) number++
  const x = metres(Math.max(...list.map(h => h.x + h.width)))
  const next = { ...hall.value, name: number + ' 号车间', id: createClientUuid(), x }
  if (Math.abs(x) > maxOffset) next.x = metres(Math.min(...list.map(h => h.x)) - next.width)
  if (!update({ ...props.plan, halls: [...list, next] })) return
  active.value = next.id
  await nextTick()
  nameField.value?.focus({ preventScroll: true })
  nameField.value?.select()
}
function applyHall() {
  const draft = { ...edit.value, name: edit.value.name.trim() }
  update({ ...props.plan, halls: props.plan.halls.map(h => h.id === draft.id ? draft : h) })
}
function removeHall() {
  const { plan } = props, id = hall.value.id
  if ([...props.occupied.keys()].some(k => splitKey(k).id === id)) {
    emit('notice', '该车间仍有项目占用，请先释放或移动项目。')
    return
  }
  if (!confirming.value) { confirming.value = true; return }
  const facilities = Object.fromEntries(Object.entries(plan.facilities).filter(([k]) => splitKey(k).id !== id))
  const halls = plan.halls.filter(h => h.id !== id)
  const annotations = plan.annotations?.filter(note => note.hallId !== id)
  if (update({ ...plan, facilities, halls, annotations })) active.value = halls[0].id
}
function applySize() {
  const next = resizePlan(props.plan, { ...sizes.value, halls: sizes.value.halls.map(h => ({ ...h })) }, props.occupied.keys(), follow.value)
  if (typeof next === 'string') emit('notice', next)
  else update(next)
}
async function editType(t?: WorkshopFacilityType) {
  editor.value = t ? { ...t, appearance: facilityAppearance(t) }
    : { id: '', name: '', color: '#b16e24', kind: 'cell', appearance: 'solid' }
  await nextTick()
  facilityName.value?.focus()
  facilityName.value?.select()
}
function applyType(reset = false) {
  const draft = reset ? original.value : editor.value
  if (props.disabled || !draft) return
  const name = draft.name.trim()
  if (!name || [...props.tools.values()].some(t => t.id !== draft.id && t.name.trim().toUpperCase() === name.toUpperCase())) {
    emit('notice', '请填写不重复的设施名称。')
    return
  }
  const item = { ...draft, id: draft.id || createClientUuid(), name }
  if (update(withFacility(props.plan, item, reset))) {
    tool.value = item.id
    editor.value = undefined
  }
}
</script>

<template>
  <div class="wm-panels" :class="{ 'wm-facility-panels': mode === 'facility' }">
  <fieldset class="wm-card wm-tools" :disabled="disabled">
    <template v-if="mode === 'arrange'">
      <div class="wm-line"><strong>车间管理 <small>{{ plan.halls.length }} 间</small></strong><button type="button" data-pdm-primary @click="addHall">新增车间</button></div>
      <nav class="wm-stack" aria-label="选择车间">
        <button v-for="h in plan.halls" :key="h.id" type="button" class="wm-hall" :aria-pressed="h.id === hall.id" @click="active = h.id">
          <strong>{{ h.name }}</strong><small>{{ h.width }} × {{ h.height }} m</small>
        </button>
      </nav>
      <label class="wm-field wm-rule">车间名称<input ref="nameField" v-model="edit.name" maxlength="64" @keydown.enter.prevent="applyHall"></label>
      <div class="wm-pair">
        <label class="wm-field">横向位置（米）<input v-model.number="edit.x" type="number" step="any" :min="-maxOffset" :max="maxOffset"></label>
        <label class="wm-field">纵向位置（米）<input v-model.number="edit.y" type="number" step="any" :min="-maxOffset" :max="maxOffset"></label>
      </div>
      <small v-if="confirming" role="alert">确认从布局中移除「{{ hall.name }}」及其所属设施和文字注释？</small>
      <div class="wm-line">
        <button v-if="!confirming" type="button" data-pdm-primary @click="applyHall">应用修改</button>
        <button v-else type="button" @click="confirming = false">取消</button>
        <button type="button" class="pdm-danger-action" :disabled="plan.halls.length < 2" @click="removeHall">{{ confirming ? '确认移除' : '移除车间' }}</button>
      </div>
      <small>位置以车间左上角为准。拖动时自动对齐，车间内的项目和设施随车间移动。</small>
    </template>
    <template v-else-if="mode === 'facility'">
      <div class="wm-line"><strong>设施布置</strong><button type="button" data-pdm-primary @click="editType()">自定义设施</button></div>
      <div v-if="editor" class="wm-inset wm-stack wm-editor" @keydown.esc.stop="editor = undefined">
        <div class="wm-line">
          <strong>{{ editor.id ? '编辑设施' : '新增设施' }}</strong>
          <button v-if="original" type="button" class="wm-restore" @click="applyType(true)">恢复默认</button>
        </div>
        <div class="wm-line wm-method">
          <label class="wm-field">设施名称<input ref="facilityName" v-model="editor.name" type="text" maxlength="64" placeholder="例如隔离护栏" @keydown.enter.prevent="applyType()"></label>
          <label class="wm-field">颜色<input v-model="editor.color" type="color"></label>
        </div>
        <label v-if="!editor.id" class="wm-field">布置方式<select v-model="editor.kind" @change="editor.appearance = null"><option value="cell">占用格子</option><option value="line">沿线绘制</option><option value="point">在线上放点</option></select></label>
        <span>外观</span>
        <nav class="wm-patterns" aria-label="设施外观">
          <button v-for="[key, name] in patternOptions" :key="key" type="button"
            :aria-pressed="facilityAppearance(editor) === key" @click="editor.appearance = key">
            <i class="wm-chip" v-bind="facilityChip({ ...editor, appearance: key })"></i>{{ name }}
          </button>
        </nav>
        <small v-if="editor.id">应用后将更新图中所有同类设施，保存布局后生效。</small>
        <div class="wm-line"><button type="button" data-pdm-primary @click="applyType()">{{ editor.id ? '应用修改' : '添加并使用' }}</button><button type="button" @click="editor = undefined">取消</button></div>
      </div>
      <template v-for="group in [{ name: '按格布置', options: cellTools, erase: 'erase-cell' }, { name: '沿边线布置', options: edgeTools, erase: 'erase-edge' }]" :key="group.erase">
        <span>{{ group.name }}</span>
        <nav class="wm-pair" :aria-label="group.name">
          <div v-for="t in group.options" :key="t.id" class="wm-option">
            <button type="button" :aria-pressed="tool === t.id" :title="t.name" @click="tool = t.id">
              <i class="wm-chip" v-bind="facilityChip(t)"></i><span>{{ t.name }}</span>
            </button>
            <button type="button" class="wm-pencil" :title="'编辑' + t.name" :aria-label="'编辑' + t.name" @click="editType(t)"><Pencil :size="13" /></button>
          </div>
          <button v-if="group.erase === 'erase-cell'" type="button" :aria-pressed="tool === annotationTool" @click="tool = annotationTool; editor = undefined"><Type :size="14" />文字注释</button>
          <button type="button" :aria-pressed="tool === group.erase" @click="tool = group.erase">{{ group.erase === 'erase-cell' ? '擦除格子' : '擦除格边' }}</button>
        </nav>
      </template>
      <div v-if="tool === annotationTool" class="wm-inset wm-stack">
        <strong>文字注释 · {{ plan.annotations?.length ?? 0 }} 条</strong>
        <span>点击格子或框选区块添加注释。点击文字可修改，拖动可移位。</span>
        <div v-for="note in plan.annotations" :key="[note.hallId, note.x, note.y].join(':')" class="wm-note-row">
          <button type="button" :title="'编辑注释 ' + note.text" @click="emit('edit-note', note)"><Pencil :size="13" /><span>{{ hallNames.get(note.hallId) }} · {{ note.text }}</span></button>
          <button type="button" :aria-label="'删除注释 ' + note.text" title="删除注释" @click="emit('remove-note', note)"><Trash2 :size="14" /></button>
        </div>
      </div>
      <div v-else class="wm-inset wm-stack"><strong>{{ selected?.name ?? '擦除设施' }}</strong><span>{{ hint }}</span></div>
      <template v-if="selected && selected.kind !== 'cell'">
        <label class="wm-field">新设施的共边归属
          <select v-model="owner">
            <option value="">自动选择左侧或上方车间</option>
            <option v-for="h in plan.halls" :key="h.id" :value="h.id">{{ h.name }}</option>
          </select>
        </label>
        <small>共边设施随所属车间移动。点位和线段不占用整格。</small>
      </template>
    </template>
    <template v-else-if="mode === 'sizes'">
      <div class="wm-line"><strong>车间尺寸</strong><small>单位为米</small></div>
      <div class="wm-dims">
        <small>车间</small><small>宽度</small><small>长度</small>
        <template v-for="h in sizes.halls" :key="h.id">
          <span>{{ h.name }}</span>
          <input v-model.number="h.width" type="number" :aria-label="h.name + '宽度'" :min="minSize" :max="maxSide" step="any">
          <input v-model.number="h.height" type="number" :aria-label="h.name + '长度'" :min="minSize" :max="maxSide" step="any">
        </template>
      </div>
      <div class="wm-line wm-rule"><strong>单元格尺寸</strong><small>所有车间共用</small></div>
      <div class="wm-pair">
        <label class="wm-field">格宽<input v-model.number="sizes.cellWidth" :min="minSize" :max="maxSide" step="any" type="number"></label>
        <label class="wm-field">格长<input v-model.number="sizes.cellHeight" :min="minSize" :max="maxSide" step="any" type="number"></label>
      </div>
      <label class="wm-follow"><input v-model="follow" type="checkbox">调整尺寸时保持相邻车间贴合</label>
      <small v-if="follow">原先紧贴的右侧或下方车间随边界移动。预览时请核对新位置，取消勾选可保留原坐标。</small>
      <small>不足一格的余量以斜纹标记。整面外墙随边长调整，修改格宽或格长会改变内部设施的实际距离。</small>
      <div class="wm-line"><button type="button" data-pdm-primary @click="applySize">预览新尺寸</button></div>
    </template>
  </fieldset>
  <section class="wm-card wm-stack wm-statistics">
    <template v-if="mode === 'facility'">
      <strong>设施统计</strong>
      <div v-for="t in measures" :key="t.id" class="wm-line wm-stat">
        <span><i class="wm-chip" v-bind="facilityChip(t)"></i>{{ t.name }}</span>
        <span>{{ t.amount }} {{ t.unit }}</span>
      </div>
    </template>
    <template v-else>
      <strong>{{ mode === 'sizes' ? '网格核对' : '布局概况' }}</strong>
      <div v-if="mode === 'sizes'" class="wm-stack">
        <div v-for="h in plan.halls" :key="h.id" class="wm-line wm-stat"><span>{{ h.name }}</span><span>{{ gridSize(plan, h).cols }} 列 × {{ gridSize(plan, h).rows }} 行</span></div>
      </div>
      <div class="wm-line wm-stat"><span>总面积</span>{{ area(total) }}</div>
      <div class="wm-line wm-stat"><span>占用及预约</span>{{ area(occupied.size * plan.cellWidth * plan.cellHeight) }}</div>
      <div class="wm-line wm-stat"><span>单格面积</span>{{ area(plan.cellWidth * plan.cellHeight) }}</div>
    </template>
  </section>
  </div>
</template>

<style scoped>
.wm-panels { display: grid; min-width: 0; grid-template-columns: minmax(0, 1fr); align-items: start; gap: 10px; }
@container wm-facility-side (min-width: 524px) {
  .wm-facility-panels { grid-template-columns: minmax(0, 1.6fr) minmax(0, 1fr); }
}
.wm-tools { margin: 0; display: grid; gap: 12px; grid-template-columns: minmax(0, 1fr); }
.wm-stack, .wm-field { display: grid; gap: 8px; min-width: 0; overflow-wrap: anywhere; }
.wm-field { gap: 5px; }
.wm-rule { padding-top: 10px; border-top: 1px solid var(--pdm-container-border, var(--pdm-border)); }
.wm-pair, .wm-dims { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px; align-items: center; }
.wm-dims { grid-template-columns: 1fr 1.3fr 1.3fr; text-align: center; overflow-wrap: anywhere; }
.wm-inset { padding: 12px; background: var(--pdm-nav-bg); border-radius: 12px; }
.wm-tools :is(input:not([type="checkbox"]), select) { width: 100%; min-width: 0; height: var(--pdm-control-height); padding: 0 9px; color: var(--pdm-text); background: var(--pdm-field-bg); border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 999px; }
.wm-follow { display: inline-flex; gap: 6px; align-items: center; }
.wm-tools :is(input, select):hover { border-color: var(--pdm-theme-accent-border); }
.wm-tools :is(input, select):focus-visible { border-color: var(--pdm-theme-accent); outline: 1px solid var(--pdm-theme-accent); }
.wm-tools input[type="text"] { border-radius: 8px; }
.wm-note-row { display:flex; align-items:center; gap:8px; }
.wm-note-row button { display:flex; align-items:center; gap:6px; color:var(--pdm-text); padding:4px; background:transparent; border:none; }
.wm-note-row button:first-child { flex:1; min-width:0; text-align:left; }
.wm-note-row button:hover { color:var(--pdm-link); }
.wm-note-row span { white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
.wm-note-row svg { flex-shrink:0; }
.wm-method .wm-field:first-child { flex: 1; }
.wm-method input[type="color"] { width: 54px; padding: 2px 5px; }
.wm-patterns { display: flex; flex-wrap: wrap; gap: 6px; }
.wm-tools .wm-restore { background: transparent; border: none; color: var(--pdm-link); padding: 0 4px; }
.wm-tools .wm-restore:hover { text-decoration: underline; }
.wm-option { display: grid; min-width: 0; position: relative; }
.wm-tools nav .wm-option button:first-child { padding-right: 30px; }
.wm-tools nav .wm-option .wm-pencil { position: absolute; right: 2px; top: 50%; transform: translateY(-50%); width: 24px; min-height: 24px; padding: 0; justify-content: center; border: 0; color: var(--pdm-text-soft); background: transparent; }
.wm-tools nav .wm-option .wm-pencil:hover { color: var(--pdm-link); background: var(--pdm-theme-accent-soft); }
.wm-tools nav button:focus-visible { outline: 2px solid var(--pdm-theme-accent); outline-offset: 1px; }
.wm-tools nav button { display: flex; gap: 7px; align-items: center; min-width: 0; min-height: var(--pdm-control-height); padding: 3px 11px; color: var(--pdm-text); background: var(--pdm-surface); border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 999px; text-align: left; }
.wm-tools nav button span { overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
.wm-tools nav button.wm-hall { justify-content: space-between; min-height: 38px; border-color: transparent; border-radius: 10px; overflow-wrap: anywhere; }
.wm-hall small { white-space: nowrap; }
.wm-tools nav button:hover:not(:disabled), .wm-tools nav button[aria-pressed="true"] { color: var(--pdm-link); background: var(--pdm-theme-accent-soft); border-color: var(--pdm-theme-accent-border); }
.wm-stat { padding: 4px 0 6px; border-bottom: 1px solid var(--pdm-border-soft); }
.wm-stat span:first-child { display: inline-flex; align-items: center; gap: 7px; min-width: 0; flex: 1; }
.wm-stat span:last-child { white-space: nowrap; }
.wm-stat:last-child { border-bottom: 0; }
</style>
