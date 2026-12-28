<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue'
import type { BatchEditChildPlanDatesInput, ChildPlanDateEdit, ChildPlanDatePreview } from '../childPlanSchedule'
import type { ProjectPlan, ProjectPlanPortfolioItem, ProjectPlanTask } from '../types'
import { userErrorMessage } from '../userErrorMessage'

type Candidate = ProjectPlanPortfolioItem & { plan: ProjectPlan }
const props = defineProps<{
  items: Candidate[]
  rootVersion: number
  statusLabel: (plan: ProjectPlan) => string
  preview: (input: BatchEditChildPlanDatesInput) => Promise<ChildPlanDatePreview[]>
  save: (input: BatchEditChildPlanDatesInput) => Promise<void>
}>()
const emit = defineEmits<{ openPlan: [projectId: string]; working: [busy: boolean] }>()
const selected = ref<string[]>([])
const mode = ref<'project' | 'task'>('project')
const days = ref<number>()
const starts = reactive<Record<string, string | undefined>>({})
const taskDates = reactive<Record<string, [string, string] | undefined>>({})
const review = ref<{ input: BatchEditChildPlanDatesInput; items: ChildPlanDatePreview[] }>()
const saving = ref(false)
const error = ref('')
function blockedReason(item: Candidate) {
  if (item.batchEditBlockedReason) return item.batchEditBlockedReason
  return mode.value === 'project' && item.plan.changeDraftSource && item.plan.tasks.some(task => task.status === 'Completed')
    ? '含已完成任务，请使用「按任务改日期」。' : ''
}
const eligible = computed(() => props.items.filter(item => !blockedReason(item)))
const chosen = computed(() => eligible.value.filter(item => selected.value.includes(item.projectId)))
const allSelected = computed(() => eligible.value.length > 0 && chosen.value.length === eligible.value.length)
let generation = 0

watch(() => [props.rootVersion, ...props.items.map(item => `${item.projectId}:${item.plan.rowVersion}:${item.batchEditBlockedReason ?? ''}`)].join('|'),
  (_key, previous) => {
    if (!previous) return
    generation++
    selected.value = []
    review.value = undefined
    for (const key of Object.keys(starts)) delete starts[key]
    for (const key of Object.keys(taskDates)) delete taskDates[key]
    if (!saving.value) error.value = '计划已更新，请重新选择。'
  })

function selectAll(checked: boolean) {
  selected.value = checked ? eligible.value.map(item => item.projectId) : []
}
function shiftSelected() {
  if (days.value === undefined || !Number.isInteger(days.value) || days.value === 0) return
  const shifted = chosen.value.map(item => {
    const day = new Date(`${item.plan.plannedStart}T00:00:00Z`)
    day.setUTCDate(day.getUTCDate() + days.value!)
    return Number.isFinite(day.getTime()) && day.getUTCFullYear() >= 1 && day.getUTCFullYear() <= 9999 ? day.toISOString().slice(0, 10) : ''
  })
  if (shifted.some(value => !value)) {
    error.value = '调整后的日期超出有效范围。'
    return
  }
  chosen.value.forEach((item, index) => { starts[item.projectId] = shifted[index] })
  error.value = ''
}
function taskRange(task: ProjectPlanTask) {
  return taskDates[task.id] ?? [task.plannedStart, task.plannedFinish]
}
function updateTaskDate(task: ProjectPlanTask, index: number, value?: string) {
  const range = taskRange(task)
  const date = value ?? ''
  taskDates[task.id] = task.isMilestone ? [date, date] : index === 0 ? [date, range[1]] : [range[0], date]
}
const changes = computed<ChildPlanDateEdit[]>(() => chosen.value.flatMap((item): ChildPlanDateEdit[] => {
  const key = { projectId: item.projectId, expectedRowVersion: item.plan.rowVersion }
  if (mode.value === 'project') {
    const startDate = starts[item.projectId]
    return startDate && startDate !== item.plan.plannedStart ? [{ ...key, startDate }] : []
  }
  const tasks = item.plan.tasks.flatMap(task => {
    const [plannedStart, plannedFinish] = taskRange(task)
    return plannedStart === task.plannedStart && plannedFinish === task.plannedFinish ? [] : [{ taskId: task.id, plannedStart, plannedFinish }]
  })
  return tasks.length ? [{ ...key, tasks }] : []
}))

async function run(action: () => Promise<void>) {
  error.value = ''
  saving.value = true
  emit('working', true)
  try { await action() }
  catch (cause) { error.value = cause instanceof Error ? userErrorMessage(cause.message) : '子项目计划处理失败，请核对后重试。' }
  finally { saving.value = false; emit('working', false) }
}
async function showReview() {
  if (!changes.value.length || saving.value) return
  const request = { expectedRootRowVersion: props.rootVersion, projects: changes.value }
  if (request.projects.some(item => item.tasks?.some(task => !task.plannedStart || !task.plannedFinish))) {
    error.value = '请填齐本次调整涉及的任务开始和完成日期。'
    return
  }
  const current = generation
  await run(async () => {
    const items = await props.preview(request)
    if (current === generation) review.value = { input: request, items }
  })
}
async function saveReview() {
  const confirmed = review.value
  if (!confirmed || saving.value) return
  await run(() => props.save(confirmed.input))
}
</script>

<template>
  <section class="pdm-child-plan-editor" aria-label="批量编辑子项目计划">
    <p v-if="error" class="pdm-child-plan-error" role="alert">{{ error }}</p>
    <template v-if="review">
      <strong>确认 {{ review.items.length }} 个子项目的排期调整</strong>
      <div class="pdm-child-plan-scroll">
        <section v-for="item in review.items" :key="item.projectId" class="pdm-child-plan-card">
          <strong>{{ item.projectCode }}</strong>
          <span>{{ item.originalStart }} ～ {{ item.originalFinish }} → {{ item.plannedStart }} ～ {{ item.plannedFinish }}</span>
          <details>
            <summary>查看 {{ item.tasks.length }} 项任务的调整</summary>
            <ul><li v-for="task in item.tasks" :key="task.taskId">{{ task.name }} · {{ task.originalStart }} ～ {{ task.originalFinish }} → {{ task.plannedStart }} ～ {{ task.plannedFinish }}</li></ul>
          </details>
        </section>
      </div>
      <div class="pdm-child-plan-actions">
        <button type="button" class="pdm-secondary-action" :disabled="saving" @click="review = undefined; error = ''">返回编辑</button>
        <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="saving" @click="saveReview">{{ saving ? '正在保存' : '确认保存' }}</button>
      </div>
    </template>
    <template v-else-if="items.length">
      <div class="pdm-child-plan-tools">
        <el-checkbox :model-value="allSelected" :indeterminate="chosen.length > 0 && !allSelected" :disabled="saving || !eligible.length" @change="selectAll(Boolean($event))">全选可编辑项</el-checkbox>
        <span>已选 {{ chosen.length }} 项</span>
        <el-radio-group v-model="mode" aria-label="调整方式" :disabled="saving">
          <el-radio-button value="project">按项目平移</el-radio-button>
          <el-radio-button value="task">按任务改日期</el-radio-button>
        </el-radio-group>
      </div>
      <div v-if="mode === 'project'" class="pdm-child-plan-tools">
        <el-input-number v-model="days" aria-label="统一平移天数" :precision="0" :controls="false" :disabled="saving" />
        <span>自然日，负数提前</span>
        <button type="button" class="pdm-secondary-action" :disabled="saving || !chosen.length || !days" @click="shiftSelected">统一平移</button>
      </div>
      <div class="pdm-child-plan-scroll">
        <section v-for="item in items" :key="item.projectId" class="pdm-child-plan-card">
          <div class="pdm-child-plan-row">
            <label>
              <input v-model="selected" type="checkbox" :value="item.projectId" :disabled="saving || !!blockedReason(item)">
              <strong>{{ item.projectCode }} · {{ item.projectName }}</strong>
            </label>
            <span>{{ item.plan.changeDraftSource ? '变更草稿' : statusLabel(item.plan) }}</span>
            <button type="button" class="pdm-text-action" :disabled="saving" @click="emit('openPlan', item.projectId)">打开计划</button>
          </div>
          <small>{{ item.plan.plannedStart }} ～ {{ item.plan.plannedFinish }}<template v-if="blockedReason(item)"> · {{ blockedReason(item) }}</template></small>
          <details>
            <summary>与主计划有 {{ item.scheduleDifferences?.length }} 项差异</summary>
            <ul><li v-for="(difference,index) in item.scheduleDifferences" :key="index">{{ difference }}</li></ul>
          </details>
          <template v-if="selected.includes(item.projectId) && !blockedReason(item)">
            <label v-if="mode === 'project'" class="pdm-child-plan-tools">
              调整后开始日期
              <el-date-picker :model-value="starts[item.projectId] ?? item.plan.plannedStart" type="date" value-format="YYYY-MM-DD" format="YYYY-MM-DD"
                :aria-label="`${item.projectCode} 调整后开始日期`" :disabled="saving" @update:model-value="starts[item.projectId] = typeof $event === 'string' ? $event : undefined" />
            </label>
            <details v-else open>
              <summary>任务日期</summary>
              <div v-for="task in item.plan.tasks" :key="task.id" class="pdm-child-plan-task">
                <strong>{{ task.name }}</strong>
                <el-date-picker :model-value="taskRange(task)[0]" type="date" value-format="YYYY-MM-DD" format="YYYY-MM-DD" :aria-label="`${item.projectCode} ${task.name} 开始日期`"
                  :disabled="saving || (!!item.plan.changeDraftSource && task.status === 'Completed')" @update:model-value="updateTaskDate(task, 0, typeof $event === 'string' ? $event : undefined)" />
                <el-date-picker :model-value="taskRange(task)[1]" type="date" value-format="YYYY-MM-DD" format="YYYY-MM-DD" :aria-label="`${item.projectCode} ${task.name} 完成日期`"
                  :disabled="saving || (!!item.plan.changeDraftSource && task.status === 'Completed')" @update:model-value="updateTaskDate(task, 1, typeof $event === 'string' ? $event : undefined)" />
              </div>
            </details>
          </template>
        </section>
      </div>
      <div class="pdm-child-plan-actions"><span>有日期变化 {{ changes.length }} 项</span><button type="button" class="pdm-primary-action" data-pdm-primary :disabled="saving || !changes.length" @click="showReview">{{ saving ? '正在核对' : '预览调整' }}</button></div>
    </template>
    <p v-else>没有排期与主计划不同的独立子计划。</p>
  </section>
</template>

<style scoped>
.pdm-child-plan-editor { display: grid; gap: 8px; min-width: 0; }
.pdm-child-plan-editor p, .pdm-child-plan-editor ul { margin-block: 0; }
.pdm-child-plan-tools, .pdm-child-plan-row, .pdm-child-plan-actions, .pdm-child-plan-task { display: flex; align-items: center; flex-wrap: wrap; gap: 6px; }
.pdm-child-plan-actions { justify-content: flex-end; }
.pdm-child-plan-tools :deep(.el-input-number) { width: 88px; }
.pdm-child-plan-editor :deep(.el-date-editor) { width: 134px; }
.pdm-child-plan-scroll { display: grid; gap: 6px; max-height: 53vh; overflow: auto; }
.pdm-child-plan-card { display: grid; gap: 5px; padding: 8px; border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 8px; }
.pdm-child-plan-row label { display: inline-flex; gap: 6px; align-items: center; margin-inline-end: auto; }
.pdm-child-plan-row :is(label, strong), .pdm-child-plan-task strong { min-width: 0; overflow-wrap: anywhere; }
.pdm-child-plan-card small, .pdm-child-plan-card details { color: var(--pdm-muted); font-size: var(--pdm-font-size-caption); }
.pdm-child-plan-task { padding-block: 4px; }
.pdm-child-plan-task strong { min-width: min(100%, 120px); }
.pdm-child-plan-error { color: var(--pdm-danger); }
</style>
