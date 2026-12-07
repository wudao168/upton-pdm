<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ElAutocomplete } from 'element-plus'
import { ChevronDown } from '@lucide/vue'
import CycleTimeProcessEditor from './CycleTimeProcessEditor.vue'
import CycleTimeResults from './CycleTimeResults.vue'
import type { PdmCustomer, ProjectSummary } from '../types'
import { maxCycleTimeJobs, maxCycleTimeStations, run, savedSyncGroups, type CycleTimeGanttRowOrder } from '../designTools/cycleTimeEngine'
import { cycleTimeReportTitle, preparePrint } from '../designTools/cycleTimeChart'
import { safeFilename, stepModuleNames } from '../designTools/cycleTimeScheme'
import { useCycleTimeScheme } from '../designTools/useCycleTimeScheme'
import { cycleTimeHistoryLabel, type CycleTimeSchemeIdentity } from '../designTools/cycleTimeHistory'
import '../designTools/cycleTime.css'

const props = defineProps<{
  scope: string
  author: string
  companyName?: string
  active: boolean
  token: string
  canSave: boolean
  initialScheme?: unknown
  initialRecord?: CycleTimeSchemeIdentity
  idSuffix?: string
  projects?: readonly ProjectSummary[]
  customers?: readonly PdmCustomer[]
}>()
const emit = defineEmits<{ saved: []; 'title-change': [title: string] }>()
const { config, result, issues, chartMessage, notice, saving, canSaveRecord, revision, saveDraft, saveScheme, openScheme, clearScheme, copyScheme, calculate, edited } = useCycleTimeScheme(props, () => emit('saved'))
const idFor = (id: string) => props.idSuffix ? `${id}-${props.idSuffix}` : id
defineExpose({ getSchemeSnapshot: copyScheme, isSaving: () => saving.value })
watch(() => config.value.project.name.trim() || config.value.project.number.trim(), title => emit('title-change', title), { immediate: true })
const root = ref<HTMLElement>()
const report = ref<HTMLElement>()
const sharedButton = ref<HTMLButtonElement>()
const sharedPopover = ref<HTMLElement>()
const sharedOpen = ref(false)
const watermarkCount = ref(0)
const date = ref('')
const printFlag = 'pdm-cycle-time-printing'
let regularTitle: string | undefined
let dateTick: ReturnType<typeof setTimeout> | undefined
let layoutObserver: ResizeObserver | undefined
let themeObserver: MutationObserver | undefined
const readMode = () => document.documentElement.dataset.pdmColorScheme === 'dark' ? 'dark' : 'light'
const mode = ref(readMode())

const referenceSuggestionLimit = 30
const availableCustomers = computed(() => props.customers?.filter(customer => customer.isActive || customer.id === config.value.project.customerId))
type ReferenceOption = Pick<ProjectSummary, 'id' | 'code' | 'name' | 'customerCode' | 'customerName'>
type ReferenceSuggestion = ReferenceOption & { value: string }

function matchingReferences(references: readonly ReferenceOption[] | undefined, query: string, valueField: 'code' | 'name') {
  const keyword = query.trim().toLocaleLowerCase()
  const matches: ReferenceSuggestion[] = []
  for (const entry of references ?? []) {
    if (!entry.code.toLocaleLowerCase().includes(keyword) && !entry.name.toLocaleLowerCase().includes(keyword)) continue
    matches.push({ id: entry.id, code: entry.code, name: entry.name, value: entry[valueField],
      customerCode: entry.customerCode, customerName: entry.customerName })
    if (matches.length === referenceSuggestionLimit) break
  }
  return matches
}

function suggestProjects(query: string, accept: (items: ReferenceSuggestion[]) => void) {
  accept(matchingReferences(props.projects, query, 'code'))
}

function suggestCustomers(query: string, accept: (items: ReferenceSuggestion[]) => void) {
  accept(matchingReferences(availableCustomers.value, query, 'name'))
}

function updateCustomerName(value: string | number) {
  const project = config.value.project
  const name = String(value)
  if (project.customer === name) return
  project.customer = name
  project.customerId = ''
  queueMicrotask(() => {
    if (config.value.project === project && project.customer === name && !project.customerId) saveDraft()
  })
}

function selectCustomer(item: ReferenceSuggestion) {
  const project = config.value.project
  project.customerId = item.id
  project.customer = item.name
  saveDraft()
}

function updateGanttRowOrder(order: CycleTimeGanttRowOrder) {
  config.value.ganttRowOrder = order
  saveDraft()
}

function updateProjectNumber(value: string | number) {
  const project = config.value.project
  const number = String(value)
  if (project.number === number) return
  project.number = number
  project.projectId = ''
  // Selecting a suggestion emits its number before the selection event saves the linked draft.
  queueMicrotask(() => {
    if (config.value.project === project && project.number === number && !project.projectId) saveDraft()
  })
}

function selectProject(item: ReferenceSuggestion) {
  const project = config.value.project
  const customerName = item.customerName?.trim() ?? ''
  const customerCode = item.customerCode?.trim().toLowerCase()
  const linkedCustomer = customerCode ? props.customers?.find(customer =>
    customer.code.trim().toLowerCase() === customerCode && (!customerName || customer.name.trim() === customerName)) : undefined
  project.projectId = item.id
  project.number = item.code
  project.name = item.name
  project.customer = customerName || linkedCustomer?.name || ''
  project.customerId = linkedCustomer?.id ?? ''
  saveDraft()
}

const modules = computed(() => [...new Set(config.value.steps.flatMap(stepModuleNames))])
const sharedModules = computed(() => new Set(config.value.sharedResources))
const visibleSharedModules = computed(() => modules.value.filter(module => sharedModules.value.has(module)))
const sharedTitle = computed(() => visibleSharedModules.value.length ? '公用模块 · ' + visibleSharedModules.value.join('、') : '选择各工位共用的模块')
const syncGroups = computed(() => savedSyncGroups(config.value))
const invalidStepIds = computed(() => new Set(issues.value.flatMap(issue => [...(issue.stepId ? [issue.stepId] : []), ...(issue.relatedStepIds ?? [])])))
const visibleIssues = computed(() => {
  if (!issues.value.length) return []
  const indexes = new Map(config.value.steps.map((step, index) => [step.id, index + 1]))
  return issues.value.slice(0, 12).map(issue => {
    const number = issue.stepId && indexes.get(issue.stepId)
    return (number ? `[${String(number).padStart(2, '0')}] ` : '') + issue.message
  })
})

function updateDate() {
  const now = new Date()
  const pad = (value: number) => String(value).padStart(2, '0')
  date.value = [now.getFullYear(), pad(now.getMonth() + 1), pad(now.getDate())].join('-')
  const midnight = new Date(now.getFullYear(), now.getMonth(), now.getDate() + 1)
  clearTimeout(dateTick)
  dateTick = setTimeout(updateDate, Math.min(midnight.getTime() - now.getTime() + 25, 60_000))
}

function updateLayout() {
  if (!root.value || !props.active) return
  const { clientWidth, clientHeight } = root.value
  watermarkCount.value = Math.max(1, Math.floor(clientWidth / 255)) * Math.ceil(clientHeight / 190)
  positionSharedPopover()
}

function onVisibilityChange() {
  if (!document.hidden) updateDate()
}

function positionSharedPopover() {
  if (!sharedOpen.value || !sharedPopover.value || !sharedButton.value) return
  const bounds = sharedButton.value.getBoundingClientRect()
  const popover = sharedPopover.value
  const margin = 8
  const gap = 4
  const below = innerHeight - bounds.bottom - margin - gap
  const above = bounds.top - margin - gap
  const opensAbove = below < 200 && above > below
  popover.style.maxHeight = `${Math.max(40, Math.min(370, opensAbove ? above : below))}px`
  popover.style.left = `${Math.max(margin, Math.min(bounds.left, innerWidth - popover.offsetWidth - margin))}px`
  popover.style.top = `${Math.max(margin, opensAbove ? bounds.top - gap - popover.offsetHeight : bounds.bottom + gap)}px`
}

async function toggleSharedPopover() {
  sharedOpen.value = !sharedOpen.value
  if (!sharedOpen.value) return
  await nextTick()
  positionSharedPopover()
  sharedPopover.value?.querySelector('input')?.focus({ preventScroll: true })
}

function closeSharedOnOutside(event: Event) {
  if (sharedOpen.value && event.target instanceof Node && !sharedButton.value?.contains(event.target) && !sharedPopover.value?.contains(event.target)) sharedOpen.value = false
}

function selectSharedModule(module: string, event: Event) {
  const selected = new Set(sharedModules.value)
  if ((event.target as HTMLInputElement).checked) selected.add(module)
  else selected.delete(module)
  config.value.sharedResources = [...selected]
  edited()
}

async function clearSync(name: string, steps: (typeof config.value.steps)[number][], event: MouseEvent) {
  if (!window.confirm(`解除「${name}」的同步关系并重新排程？`)) return
  const details = (event.currentTarget as HTMLElement).closest('details')
  for (const step of steps) step.sync = ''
  edited()
  await nextTick()
  if (syncGroups.value.length) details?.querySelector('summary')?.focus()
  else root.value?.querySelector<HTMLElement>('.editor-host .cte-input, .editor-host .cte-empty-add')?.focus()
}

function onKeyDown(event: KeyboardEvent) {
  if (!props.active) return
  if (event.key === 'Escape' && sharedOpen.value) {
    sharedOpen.value = false
    sharedButton.value?.focus()
  }
  if (props.canSave && (event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === 's') {
    event.preventDefault()
    void saveScheme()
  }
}

function onDragOver(event: DragEvent) {
  if (!event.dataTransfer?.types.includes('Files')) return
  event.preventDefault()
  event.dataTransfer.dropEffect = 'copy'
}

function onDrop(event: DragEvent) {
  const files = event.dataTransfer?.files
  if (!files?.length) return
  event.preventDefault()
  sharedOpen.value = false
  void openScheme(files)
}

function beforePrint() {
  if (!props.active || !report.value) return
  updateDate()
  regularTitle ??= document.title
  document.title = safeFilename([config.value.project.number, config.value.project.name, cycleTimeReportTitle, date.value].filter(Boolean).join('_'))
  document.documentElement.classList.add(printFlag)
  try {
    preparePrint(report.value, config.value, result.value ?? run(config.value), { date: date.value, companyName: props.companyName })
  } catch {
    const message = document.createElement('p')
    message.textContent = '无法生成节拍分析报告，请核对工序设置。'
    report.value.replaceChildren(message)
  }
}

function afterPrint() {
  if (regularTitle === undefined) return
  document.title = regularTitle
  regularTitle = undefined
  document.documentElement.classList.remove(printFlag)
  report.value?.replaceChildren()
}

function printReport() {
  window.print()
}

watch(() => props.active, active => {
  if (!active) sharedOpen.value = false
  else void nextTick(updateLayout)
})

onMounted(() => {
  calculate()
  updateDate()
  updateLayout()
  if (root.value) {
    layoutObserver = new ResizeObserver(updateLayout)
    layoutObserver.observe(root.value)
  }
  document.addEventListener('pointerdown', closeSharedOnOutside)
  document.addEventListener('focusin', closeSharedOnOutside)
  document.addEventListener('keydown', onKeyDown)
  document.addEventListener('visibilitychange', onVisibilityChange)
  window.addEventListener('focus', updateDate)
  window.addEventListener('scroll', positionSharedPopover, true)
  window.addEventListener('beforeprint', beforePrint)
  window.addEventListener('afterprint', afterPrint)
  themeObserver = new MutationObserver(() => { mode.value = readMode() })
  themeObserver.observe(document.documentElement, { attributes: true, attributeFilter: ['data-pdm-color-scheme'] })
})

onBeforeUnmount(() => {
  layoutObserver?.disconnect()
  clearTimeout(dateTick)
  document.removeEventListener('pointerdown', closeSharedOnOutside)
  document.removeEventListener('focusin', closeSharedOnOutside)
  document.removeEventListener('keydown', onKeyDown)
  document.removeEventListener('visibilitychange', onVisibilityChange)
  window.removeEventListener('focus', updateDate)
  window.removeEventListener('scroll', positionSharedPopover, true)
  window.removeEventListener('beforeprint', beforePrint)
  window.removeEventListener('afterprint', afterPrint)
  themeObserver?.disconnect()
  afterPrint()
})
</script>

<template>
  <div ref="root" class="cycle-time" :data-mode="mode" @dragover="onDragOver" @drop="onDrop">
    <div class="app-shell">
      <header class="topbar">
        <div v-if="$slots['tab-actions']" class="cycle-time-tab-tools" role="group" aria-label="节拍页签操作">
          <slot name="tab-actions" />
        </div>
        <div class="toptools">
          <span class="date-chip">日期 / Date <time :datetime="date">{{ date }}</time></span>
          <button type="button" class="btn-print" :disabled="!result" @click="printReport">打印</button>
          <button type="button" class="pdm-danger-action" :disabled="saving" @click="clearScheme">清空</button>
          <button
            type="button" class="btn-primary" data-pdm-primary :disabled="!canSaveRecord || saving"
            :title="canSave && !canSaveRecord ? '仅方案保存者可以更新原记录，可复制为新方案。' : `Ctrl+S 保存至${cycleTimeHistoryLabel}`"
            @click="saveScheme"
          >保存</button>
        </div>
      </header>

      <section class="section">
        <div class="section-bar"><h2>项目信息 <span class="en">/ Project Details</span></h2></div>
        <div class="form-grid project-fields">
          <label class="field">
            <span class="field-label">项目号 <span class="en">Project No.</span></span>
            <ElAutocomplete
              :id="idFor('pNumber')"
              :model-value="config.project.number"
              :fetch-suggestions="suggestProjects"
              aria-label="项目号"
              maxlength="160"
              @update:model-value="updateProjectNumber"
              @select="item => selectProject(item as ReferenceSuggestion)"
            >
              <template #default="{ item }">{{ item.code }} · {{ item.name }}</template>
            </ElAutocomplete>
          </label>
          <label class="field"><span class="field-label">项目名称 <span class="en">Project Name</span></span><input :id="idFor('pName')" v-model="config.project.name" :readonly="Boolean(config.project.projectId)" maxlength="240" @input="saveDraft()"></label>
          <label class="field">
            <span class="field-label">客户名称 <span class="en">Customer</span></span>
            <ElAutocomplete
              :id="idFor('pCustomer')"
              :model-value="config.project.customer"
              :fetch-suggestions="suggestCustomers"
              aria-label="客户名称"
              placeholder="输入或选择客户"
              maxlength="255"
              clearable
              @update:model-value="updateCustomerName"
              @select="item => selectCustomer(item as ReferenceSuggestion)"
            >
              <template #default="{ item }">{{ item.name }} · {{ item.code }}</template>
            </ElAutocomplete>
          </label>
          <label class="field"><span class="field-label">方案人员 <span class="en">Prepared by</span></span><input :id="idFor('pAuthor')" :value="author" readonly></label>
          <label class="field"><span class="field-label">产品名称 <span class="en">Product Name</span></span><input :id="idFor('pProductName')" v-model="config.project.productName" maxlength="240" @input="saveDraft()"></label>
          <label class="field project-note"><span class="field-label">备注信息 <span class="en">Remarks</span></span><textarea :id="idFor('pNotes')" v-model="config.project.notes" rows="2" placeholder="填写动作条件、测量依据或方案假设 / Add timing conditions or assumptions" @input="saveDraft()"></textarea></label>
        </div>
      </section>

      <section class="section">
        <div class="section-bar"><h2>工序设置 <span class="en">/ Process Setup</span></h2></div>
        <div class="metrics process-fields" role="group" aria-label="工序参数">
          <div class="metric">
            <label :for="idFor('pRequiredCycleTime')">需求节拍 <span class="en">Required cycle</span></label>
            <span class="field-value process-measure">
              <input :id="idFor('pRequiredCycleTime')" v-model.number="config.project.requiredCycleTime" class="process-number" type="number" min="0" step="any" @input="saveDraft()">
              <small>s/pc</small>
            </span>
          </div>
          <div class="metric">
            <label :for="idFor('quantity')">生产件数 <span class="en">Quantity</span></label>
            <input :id="idFor('quantity')" v-model.number="config.quantity" class="process-number" type="number" min="1" step="1" title="本次计划生产的总件数" @input="edited">
          </div>
          <div class="metric">
            <label :for="idFor('feed')">来料间隔 <span class="en">Feed interval</span></label>
            <span class="field-value process-measure"><input :id="idFor('feed')" v-model.number="config.feed" class="process-number" type="number" min="0" step="any" title="相邻两次循环投料的间隔" @input="edited"><small>s</small></span>
          </div>
          <div class="metric">
            <label :for="idFor('feedQuantity')">投料数量 <span class="en">Parts per cycle</span></label>
            <input :id="idFor('feedQuantity')" v-model.number="config.feedQuantity" class="process-number" type="number" min="1" :max="maxCycleTimeJobs" step="1" title="每次加工循环同时处理的件数" @input="edited">
          </div>
          <div class="metric">
            <label :for="idFor('stations')">工位数 <span class="en">Stations</span></label>
            <input :id="idFor('stations')" v-model.number="config.stations" class="process-number" type="number" min="1" :max="maxCycleTimeStations" step="1" :aria-describedby="idFor('cycle-time-station-help')" @input="edited">
          </div>
          <div class="metric">
            <span :id="idFor('cycle-time-shared-label')" class="metric-label">公用模块 <span class="en">Shared modules</span></span>
            <button ref="sharedButton" type="button" class="module-select" :aria-labelledby="idFor('cycle-time-shared-label') + ' ' + idFor('cycle-time-shared-count')" :aria-controls="idFor('cycle-time-shared-popover')" :aria-expanded="sharedOpen" :title="sharedTitle" @click="toggleSharedPopover">
              <strong :id="idFor('cycle-time-shared-count')" class="module-count">{{ visibleSharedModules.length }}</strong>
              <ChevronDown class="cte-picker-chevron" :size="14" aria-hidden="true" />
            </button>
          </div>
        </div>
        <p v-show="Number(config.feedQuantity) > 1 || Number(config.stations) > 1" :id="idFor('cycle-time-station-help')" class="station-help">
          <template v-if="Number(config.feedQuantity) > 1">工序时长按一次循环填写。单件节拍＝循环节拍÷每循环投料件数。</template>
          <template v-if="Number(config.stations) > 1">每个循环进入首个空闲工位，完工后释放工位。公用模块在全线独占，其他模块每个工位各一套。</template>
        </p>
        <div v-show="sharedOpen" :id="idFor('cycle-time-shared-popover')" ref="sharedPopover" class="shared-popover" role="group" :aria-labelledby="idFor('cycle-time-shared-heading')">
          <p :id="idFor('cycle-time-shared-heading')" class="shared-heading">公用模块 / Shared modules</p>
          <p class="shared-help">勾选所有工位共用的模块，例如上下料机器人。 / Select modules shared across stations, such as a loading robot.</p>
          <div class="shared-options">
            <label v-for="module in modules" :key="module" class="shared-option"><input type="checkbox" :checked="sharedModules.has(module)" @change="selectSharedModule(module, $event)">{{ module }}</label>
            <p v-if="!modules.length">先在工序的模块列添加模块。</p>
          </div>
        </div>
        <CycleTimeProcessEditor :key="revision" :config="config" :invalid-step-ids="invalidStepIds" @change="edited" />
        <details v-if="syncGroups.length" class="legacy-sync">
          <summary>旧方案的同步关系正在参与计算 / Saved synchronization is active</summary>
          <div v-for="[name, members] in syncGroups" :key="name" class="legacy-sync-group">
            <span>{{ name }} · {{ members.map(member => member.label).join('、') }}</span>
            <button type="button" :aria-label="`解除同步 · ${name}`" @click="clearSync(name, members.map(member => member.step), $event)">解除同步 / Remove sync</button>
          </div>
        </details>
        <div class="errors" :class="{ shown: issues.length }" role="alert">
          <div v-for="(issue, index) in visibleIssues" :key="index">{{ issue }}</div>
          <div v-if="issues.length > visibleIssues.length">… +{{ issues.length - visibleIssues.length }}</div>
        </div>
      </section>

      <CycleTimeResults
        :config="config" :result="result" :message="chartMessage" :revision="revision" :mode="mode" :active="active" :id-suffix="idSuffix"
        :row-order="config.ganttRowOrder" @row-order-change="updateGanttRowOrder"
      />
      <div class="notice" role="status">{{ notice }}</div>
      <div class="watermarks" aria-hidden="true"><span v-for="index in watermarkCount" :key="index">阿普顿自动化系统有限公司</span></div>
    </div>
  </div>
  <Teleport to="body"><div v-if="active" ref="report" class="cycle-time-print print-root"></div></Teleport>
</template>
