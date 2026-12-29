<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { RotateCw as RefreshCw, Save } from '@lucide/vue'
import { getProjectBudget, saveProjectBudget, getBudgetAssessments } from '../api'
import { assessmentItemTotal, assessmentLineTotal, assessmentSum, budgetCategories, calculateBudgetRow, uppercaseMoney } from '../projectBudget'
import type { BudgetLine, ProjectBudget, AssessmentDirectory } from '../projectBudget'
import BudgetAssessmentManager from './BudgetAssessmentManager.vue'
import BudgetNotesDialog from './BudgetNotesDialog.vue'
import BudgetAdditionHistory from './BudgetAdditionHistory.vue'
import { applicationBudgetTotal, budgetComparison, budgetDelta, budgetDifference } from '../applicationBudget'
import BudgetSettlementCards from './BudgetSettlementCards.vue'
import ExpenseRequests from './ExpenseRequests.vue'
import ProjectBonusManager from './ProjectBonusManager.vue'
import { ElMessage } from '../statusMessage'

const props = defineProps<{ project: { id: string; effectiveProjectPermissions?: string[] }; bonusPermissions?: string[]; token?: string }>()
const emit = defineEmits<{ adjusted: [] }>()
const historyCategory = ref<string | null>(null)
const subTab = ref<'summary' | 'assessment' | 'expenses' | 'bonus' | null>(null)
const canViewBudget = computed(() => props.project.effectiveProjectPermissions?.includes('project.budget.view') === true)
const canViewExpenses = computed(() => props.project.effectiveProjectPermissions?.includes('project.expense.view') === true)
const canViewBonus = computed(() => (props.bonusPermissions ?? props.project.effectiveProjectPermissions)?.includes('project.bonus.view') === true)
const firstTab = () => canViewBudget.value ? 'summary' : canViewExpenses.value ? 'expenses' : canViewBonus.value ? 'bonus' : null
const bonusDirty = ref(false)
const expenseDirty = ref(false)
const assessmentDirty = ref(false)
const assessments = ref<AssessmentDirectory>({ sheets: [], amounts: {} })
const correctedCategories = computed(() => new Set(assessments.value.sheets.flatMap(sheet => sheet.groups
  .filter(group => group.category !== 'Labor' && group.items.some(item => item.quantity != null && item.purchaseCorrection?.unitPrice != null))
  .map(group => group.category))))
const budget = ref<ProjectBudget | null>(null)
const draft = ref<BudgetLine[]>([])
const orderCategories = ref<Record<string, string>>({})
const loading = ref(false)
const saving = ref(false)
const error = ref('')
const assessmentWarning = ref('')
const noteCategory = ref<string | null>(null)
const noteSaving = ref(false)
const settlementSaving = ref(false)
const categoryNotes = (category: string) => (budget.value?.notes ?? []).filter(note => note.category === category).slice().reverse()
const latestNote = (category: string) => categoryNotes(category)[0]?.content ?? draft.value.find(line => line.category === category)?.note ?? ''
function openNotes(category: string) { noteCategory.value = category }
function settlementUpdated(result: ProjectBudget) {
  if (budget.value && props.project.id === result.projectId) budget.value = { ...budget.value, canEditSettlement: result.canEditSettlement, settlementFromApplication: result.settlementFromApplication, settlementLines: result.settlementLines, settlementAmount: result.settlementAmount, bonusRate: result.bonusRate, bonusAmount: result.bonusAmount }
  notesAdded(result)
}
function notesAdded(result: ProjectBudget) {
  if (budget.value && props.project.id === result.projectId) budget.value = { ...budget.value, notes: result.notes, canAddNote: result.canAddNote, rowVersion: result.rowVersion, updatedBy: result.updatedBy, updatedAt: result.updatedAt }
  const sheet = assessments.value.sheets.find(sheet => sheet.projectId === result.projectId)
  if (sheet) { sheet.rowVersion = result.rowVersion; sheet.canAddNote = result.canAddNote; sheet.notes = result.notes?.filter(note => note.category === 'Assessment') ?? [] }
}
let loadSequence = 0
onBeforeUnmount(() => { loadSequence++ })
const additions = computed(() => budget.value?.additions ?? [])
const pending = computed(() => additions.value.filter(entry => !entry.handledAt))
const canComplete = computed(() => budget.value?.canCompleteAdjustment === true && pending.value.length > 0)
const comparison = computed(() => budgetComparison(Object.fromEntries(
  (budget.value?.rows ?? []).map(row => [row.input.category, row.originalBudgetAmount ?? null])
), additions.value))
const showChanges = computed(() => budget.value?.canViewOriginalBudget && additions.value.length > 0)
const latestTotal = computed(() => applicationBudgetTotal(comparison.value.latest))
const nextReserve = computed(() => budget.value?.balanceReserve ? budgetDifference(latestTotal.value,
  applicationBudgetTotal(Object.fromEntries(draft.value.filter(line => line.category !== 'RiskReserve').map(line => [line.category, line.budgetAmount])))) : null)
const editingAmounts = computed(() => draft.value.some((line, i) => line.budgetAmount !== budget.value?.rows[i]?.input.budgetAmount))
const rows = computed(() => {
  const originalAmounts = new Map(budget.value?.rows.map(row => [row.input.category, row.originalBudgetAmount]))
  return draft.value.map(source => {
    const input = source.category === 'RiskReserve' && nextReserve.value != null && editingAmounts.value
      ? { ...source, budgetAmount: Math.max(0, nextReserve.value) } : source
    const orders = budget.value?.orders.filter(order => orderCategories.value[order.key] === input.category) ?? []
    const amount = orders.length && orders.every(order => order.amount != null) ? orders.reduce((sum, order) => sum + order.amount!, 0) : null
    return { ...calculateBudgetRow(input, amount, orders.some(order => order.amount == null)), originalBudgetAmount: originalAmounts.get(input.category) ?? null }
  })
})
const groups = computed(() => {
  const view = budget.value
  const legacyBudgetEdit = view?.canEditBudget ?? view?.canEdit ?? false
  const legacyActualEdit = view?.canEditActual ?? view?.canEdit ?? false
  return [
    {
      title: '物料成本', labor: false, budgetLabel: '预算金额', actualLabel: '实际金额',
      canEditBudgetAmount: view?.canEditMaterialBudgetAmount ?? legacyBudgetEdit,
      canEditActualAmount: view?.canEditMaterialActualAmount ?? legacyActualEdit,
      rows: rows.value.filter(row => !budgetCategories.find(category => category.key === row.input.category)?.labor)
    },
    {
      title: '人工成本', labor: true, budgetLabel: '预算工时费用', actualLabel: '实际工时费用',
      canEditBudgetAmount: view?.canEditLaborBudgetAmount ?? legacyBudgetEdit,
      canEditActualAmount: view?.canEditLaborActualAmount ?? legacyActualEdit,
      rows: rows.value.filter(row => budgetCategories.find(category => category.key === row.input.category)?.labor)
    }
  ]
})
const total = (values: Array<number | null>) => values.some(value => value != null) ? values.reduce<number>((sum, value) => sum + (value ?? 0), 0) : null
const remaining = (row: { budgetAmount: number | null; actualAmount: number | null }) => row.budgetAmount == null || row.actualAmount == null ? null : Math.round((row.budgetAmount - row.actualAmount) * 100) / 100
const groupTotals = (items: typeof rows.value) => ({ budgetAmount: total(items.map(row => row.budgetAmount)), actualAmount: total(items.map(row => row.actualAmount)), remaining: total(items.map(remaining)), assessmentAmount: total(items.map(row => assessments.value.amounts[row.input.category] ?? null)) })
const canViewOriginalBudget = computed(() => budget.value?.canViewOriginalBudget === true)
const difference = (category: string, execution: number | null) => {
  const view = budget.value
  if (!view || view.originalBudgetSourceProjectCode || view.canViewBudget === false || category === 'RiskReserve') return null
  if (comparison.value.original[category] == null && comparison.value.added[category] == null && execution == null) return null
  return budgetDifference(comparison.value.latest[category], execution)
}
const costTableMinWidth = computed(() => showChanges.value ? 1170 : canViewOriginalBudget.value ? 800 : undefined)
const costColumnWidths = computed(() => showChanges.value ? [8,10,9,10,11,9,9,10,9,7,8] : canViewOriginalBudget.value ? [12, 13, 14, 12, 14, 13, 8, 14] : [13, 15, 15, 15, 15, 9, 18])
const usageAlert = (row: { budgetAmount: number | null; actualAmount: number | null }) => row.budgetAmount == null || row.actualAmount == null ? 'Incomplete'
  : row.actualAmount > row.budgetAmount ? 'Overrun' : row.budgetAmount > 0 && row.actualAmount >= row.budgetAmount * .9 ? 'Warning' : 'Normal'
const ratio = (amount: number | null, base: number | null) => amount == null || base == null || base <= 0 ? '—' : `${(amount / base * 100).toFixed(1)}%`
const cards = computed(() => {
  const planned = total(rows.value.map(row => row.budgetAmount))
  const actual = total(rows.value.map(row => row.actualAmount))
  return [
    { title: '预算金额', value: planned, proportion: null, status: '', warning: false },
    { title: '实际金额及占比', value: actual, proportion: ratio(actual, planned), status: usageAlert({ budgetAmount: planned, actualAmount: actual }), warning: planned != null && actual != null && actual > planned },
    { title: '物料成本及占比', value: groupTotals(groups.value[0]!.rows).actualAmount, proportion: ratio(groupTotals(groups.value[0]!.rows).actualAmount, actual), status: 'Material', warning: false },
    { title: '人工成本及占比', value: groupTotals(groups.value[1]!.rows).actualAmount, proportion: ratio(groupTotals(groups.value[1]!.rows).actualAmount, actual), status: 'Labor', warning: false },
  ]
})
const changed = computed(() => !!budget.value && (JSON.stringify(draft.value) !== JSON.stringify(budget.value.rows.map(row => row.input))
  || budget.value.orders.some(order => orderCategories.value[order.key] !== order.category)))
const editable = computed(() => !!budget.value?.canEdit && !loading.value && !saving.value)
const canEditOrderCategories = computed(() => editable.value && (budget.value?.canEditBudget ?? budget.value?.canEdit))
const name = (category: string) => budgetCategories.find(item => item.key === category)?.name ?? category
const money = (value: number | null) => value == null ? '—' : `¥ ${value.toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`
const alertName = (value: string) => ({ Overrun: '超预算', Warning: '接近预算', Incomplete: '待完善', Normal: '正常' }[value] ?? value)
function accept(result: ProjectBudget) {
  budget.value = result
  draft.value = result.rows.map(row => ({ ...row.input }))
  orderCategories.value = Object.fromEntries(result.orders.map(order => [order.key, order.category]))
}
function assessmentsSaved(result: AssessmentDirectory) {
  const updates = new Map(result.sheets.map(sheet => [sheet.projectId, sheet]))
  const sheets = assessments.value.sheets.map(sheet => updates.get(sheet.projectId) ?? sheet)
  for (const sheet of result.sheets) if (!sheets.some(existing => existing.projectId === sheet.projectId)) sheets.push(sheet)
  const amounts: AssessmentDirectory['amounts'] = {}
  const add = (category: string | null | undefined, amount: number | null) => {
    if (category && amount != null) amounts[category] = (amounts[category] ?? 0) + amount
  }
  for (const sheet of sheets) for (const group of sheet.groups) {
    if (group.category === 'Labor') for (const item of group.items) add(item.laborCategory ?? group.laborCategory, assessmentLineTotal(item.quantity, item.unitPrice))
    else add(group.category, assessmentSum(group.items.map(assessmentItemTotal)))
  }
  assessments.value = { ...assessments.value, sheets, amounts, laborRates: result.laborRates ?? assessments.value.laborRates, ratesRowVersion: result.ratesRowVersion ?? assessments.value.ratesRowVersion }
  const current = sheets.find(sheet => sheet.projectId === props.project.id)
  if (budget.value && current) budget.value = { ...budget.value, rowVersion: current.rowVersion }
  assessmentDirty.value = false
}
async function load() {
  const sequence = ++loadSequence
  saving.value = false
  assessmentWarning.value = ''
  budget.value = null
  draft.value = []
  assessments.value = { sheets: [], amounts: {} }
  error.value = ''
  if (!canViewBudget.value) { loading.value = false; return }
  if (!props.token) { error.value = '请登录后查看项目预算。'; return }
  loading.value = true
  try { const [result, evaluation] = await Promise.all([getProjectBudget(props.project.id, props.token), getBudgetAssessments(props.project.id, props.token)]); if (sequence === loadSequence) { accept(result); assessments.value = evaluation; assessmentDirty.value = false } }
  catch (cause) { if (sequence === loadSequence) error.value = cause instanceof Error ? cause.message : '预算加载失败' }
  finally { if (sequence === loadSequence) loading.value = false }
}
async function save() {
  const token = props.token
  if (!token || !budget.value || saving.value || (!changed.value && !canComplete.value)) return
  const adjustThroughId = canComplete.value ? pending.value.at(-1)?.id : undefined
  const projectId = props.project.id
  const sequence = loadSequence
  saving.value = true
  try {
    const result = await saveProjectBudget(projectId, { lines: draft.value, expectedRowVersion: budget.value.rowVersion, orderCategories: orderCategories.value, ...(adjustThroughId ? { adjustThroughId } : {}) }, token)
    if (sequence !== loadSequence) return
    // 汇总已提交。评估目录可能涉及其他项目，重读失败不能继续用旧版本，也不能让用户重复保存。
    accept(result)
    if (adjustThroughId) emit('adjusted')
    try {
      const evaluation = await getBudgetAssessments(projectId, token)
      if (sequence !== loadSequence) return
      assessments.value = evaluation
      assessmentWarning.value = ''
      ElMessage.success(adjustThroughId ? '执行预算已保存，调整待办已完成。' : '预算已保存')
    } catch {
      if (sequence !== loadSequence) return
      assessments.value = { sheets: [], amounts: {} }
      assessmentWarning.value = '预算已保存，预算评估暂时无法读取。请点击刷新重试，无需重复保存。'
    }
  } catch (cause) {
    if (sequence === loadSequence) ElMessage.error(cause instanceof Error ? cause.message : '预算保存失败')
  } finally {
    if (sequence === loadSequence) saving.value = false
  }
}
// 同一项目的后台更新和登录续期不能重置页签或未保存内容。
watch([() => props.project.id, () => Boolean(props.token)], () => {
  subTab.value = firstTab()
  bonusDirty.value = assessmentDirty.value = expenseDirty.value = false
}, { immediate: true })
watch([() => props.project.id, () => Boolean(props.token), canViewBudget], () => {
  noteCategory.value = historyCategory.value = null
  assessmentDirty.value = false
  void load()
}, { immediate: true })
watch([canViewBudget, canViewExpenses, canViewBonus], ([summary, expenses, bonus]) => {
  if (!expenses) expenseDirty.value = false
  if (!bonus) bonusDirty.value = false
  if (subTab.value == null || (subTab.value === 'expenses' && !expenses) || (subTab.value === 'bonus' && !bonus)
    || (!summary && (subTab.value === 'summary' || subTab.value === 'assessment'))) subTab.value = firstTab()
})
</script>

<template>
  <section class="pdm-budget" v-loading="loading">
    <nav class="pdm-budget__tabs pdm-project-subtabs pdm-segmented" aria-label="预算页面" role="tablist">
      <button v-if="canViewBudget" role="tab" :aria-selected="subTab === 'summary'" :class="{ 'is-active': subTab === 'summary' }" :disabled="assessmentDirty || expenseDirty || bonusDirty" @click="subTab = 'summary'">预算汇总</button>
      <button v-if="canViewBudget" role="tab" :aria-selected="subTab === 'assessment'" :class="{ 'is-active': subTab === 'assessment' }" :disabled="saving || !!assessmentWarning || changed || expenseDirty || bonusDirty" @click="subTab = 'assessment'">预算评估</button>
      <button v-if="canViewExpenses" role="tab" :aria-selected="subTab === 'expenses'" :class="{ 'is-active': subTab === 'expenses' }" :disabled="changed || assessmentDirty || bonusDirty" @click="subTab = 'expenses'">费用申请</button>
      <button v-if="canViewBonus" role="tab" :aria-selected="subTab === 'bonus'" :class="{ 'is-active': subTab === 'bonus' }" :disabled="changed || assessmentDirty || expenseDirty" @click="subTab = 'bonus'">项目奖金</button>
    </nav>
    <p v-if="!subTab" class="pdm-inline-info">当前项目暂无可查看的预算、费用申请或奖金内容。</p>
    <ProjectBonusManager v-if="subTab === 'bonus'" :key="project.id" :project-id="project.id" :token="token" @dirty="bonusDirty = $event" />
    <ExpenseRequests v-if="subTab === 'expenses'" :key="project.id" :project-id="project.id" :token="token" @dirty="expenseDirty = $event" />
    <BudgetNotesDialog v-if="budget" :model-value="noteCategory !== null" :project-id="project.id" :category="noteCategory ?? ''" :title="`${noteCategory ? name(noteCategory) : ''}备注`" :notes="budget.notes ?? []" :row-version="budget.rowVersion" :can-add-note="budget.canAddNote" :token="token" :busy="saving" @update:model-value="value => { if (!value) noteCategory = null }" @added="notesAdded" @saving="noteSaving = $event" />
    <el-alert v-if="error && (subTab === 'summary' || subTab === 'assessment')" :title="error" type="error" :closable="false" />
    <el-alert v-if="assessmentWarning && subTab === 'summary'" :title="assessmentWarning" type="warning" :closable="false" />
    <template v-if="budget && (subTab === 'summary' || subTab === 'assessment')">
      <p v-if="budget.isDepartmentScoped" class="pdm-inline-info">仅显示明确归属本部门的预算和实际金额，合计仅包含本部门数据。</p>

      <BudgetAssessmentManager v-if="subTab === 'assessment'" :directory="assessments" :token="token" @saved="assessmentsSaved" @note-added="notesAdded" @dirty="assessmentDirty = $event" />
      <div v-if="subTab === 'summary'" class="pdm-budget__summary">
      <div class="pdm-budget__cards" :class="{ 'is-settlement-hidden': !budget.canViewSettlement }">
        <BudgetSettlementCards :budget="budget" :token="token" :busy="saving || noteSaving" @updated="settlementUpdated" @saving="settlementSaving = $event" />
        <article v-for="card in cards" :key="card.title" :class="{ 'is-overrun': card.warning }">
          <div class="pdm-budget__card-heading"><span :title="card.title">{{ card.title }}</span></div>
          <div class="pdm-budget__card-value"><strong>{{ money(card.value) }}</strong><strong v-if="card.proportion !== null" class="pdm-budget__ratio" :data-status="card.status">{{ card.proportion }}</strong></div>
          <span class="pdm-budget__card-caption"><template v-if="card.value != null"><span v-if="card.title !== '预算金额'" class="pdm-budget__currency">人民币</span>{{ uppercaseMoney(card.value).slice(3) }}</template><template v-else>—</template></span>
        </article>
      </div>
      <section class="pdm-panel pdm-budget__section pdm-budget__costs">
        <BudgetAdditionHistory v-if="historyCategory !== null && token" :token="token" :source="{ projectId: project.id }"
          :entries="additions" :category="historyCategory" @close="historyCategory = null" />
        <div v-if="showChanges" class="budget-changes-summary">
          <strong v-if="budget.originalBudgetSourceProjectCode">主项目 {{ budget.originalBudgetSourceProjectCode }} · 未分摊</strong>
          <span v-if="budget.isDepartmentScoped || !budget.canViewReserve">可见分类合计</span>
          <span>原立项 {{ money(applicationBudgetTotal(comparison.original)) }}</span>
          <strong class="addition-value">累计追加 {{ budgetDelta(applicationBudgetTotal(comparison.added)) }}</strong>
          <strong>最新立项 {{ money(latestTotal) }}</strong>
          <span v-if="pending.length && !budget.originalBudgetSourceProjectCode" class="pending-count">{{ pending.length }} 笔待调整</span>
          <button type="button" class="pdm-secondary-action" @click="historyCategory = ''">追加记录</button>
        </div>
        <p v-if="nextReserve != null && (editingAmounts || canComplete)" class="pdm-inline-info" :class="{ 'is-overrun': nextReserve < 0 }">
          {{ nextReserve < 0 ? '已超出最新立项预算 ' + money(-nextReserve) + '，请调减后保存。' : '保存后风险预留为 ' + money(nextReserve) + '。' }}
          <template v-if="canComplete">确认后将完成本项目当前全部预算调整待办。</template>
        </p>
        <div v-for="(group, index) in groups" :key="group.title" class="pdm-budget__group">
        <header><h3>{{ group.title }}</h3><div v-if="index === 0" class="pdm-budget__actions">
          <button type="button" class="pdm-secondary-action" :disabled="loading || saving || noteSaving || settlementSaving || changed" @click="load"><RefreshCw :size="14" />刷新</button>
          <button v-if="budget?.canEdit" type="button" class="pdm-primary-action" :class="{ 'complete-budget': canComplete }"
            :disabled="saving || noteSaving || settlementSaving || loading || (!changed && !canComplete) || ((editingAmounts || canComplete) && (nextReserve ?? 0) < 0)"
            @click="save"><Save :size="14" />{{ saving ? '保存中…' : canComplete ? '保存并完成调整' : '保存预算' }}</button>
        </div></header>
        <div class="pdm-budget__scroll">
          <table :data-pdm-min-width="costTableMinWidth" :style="{ minWidth: costTableMinWidth ? `${costTableMinWidth}px` : undefined }">
            <colgroup><col v-for="(width, index) in costColumnWidths" :key="index" :style="{ width: `${width}%` }" /></colgroup>
            <thead>
              <tr>
                <th>费用分类</th>
                <th v-if="canViewOriginalBudget" class="pdm-budget__original-amount"
                  :title="budget.originalBudgetSourceProjectCode ? `主项目 ${budget.originalBudgetSourceProjectCode} 的立项申请金额，未分摊至子项目` : '立项申请中填入的原始金额'">
                  {{ budget.originalBudgetSourceProjectCode ? '主项目立项金额' : showChanges ? '原立项预算' : '立项申请金额' }}
                </th>
                <template v-if="showChanges"><th>累计追加</th><th>最新立项</th></template>
                <th class="budget-plan">{{ showChanges ? '执行预算' : group.budgetLabel }}</th>
                <th v-if="showChanges" title="最新立项减执行预算。允许在预算总额内跨分类分配">分配差额</th><th>评估金额</th><th class="budget-actual">{{ group.actualLabel }}</th><th>{{ group.labor ? '剩余工时费用' : '剩余预算' }}</th><th>预警</th><th>备注</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="row in group.rows" :key="row.input.category">
                <th>{{ name(row.input.category) }}</th>
                <td v-if="canViewOriginalBudget" class="pdm-budget__original-amount">{{ money(row.originalBudgetAmount) }}</td>
                <template v-if="showChanges">
                  <td><button v-if="row.input.category in comparison.added" type="button" class="addition-value"
                    :aria-label="name(row.input.category) + '追加记录'" @click="historyCategory = row.input.category">{{ comparison.added[row.input.category] ? budgetDelta(comparison.added[row.input.category]) : '已冲销' }}</button><template v-else>—</template></td>
                  <td>{{ money(comparison.latest[row.input.category] ?? null) }}</td>
                </template>
                <td class="budget-plan"><span v-if="budget.canViewBudget === false && !group.canEditBudgetAmount">无权查看</span><el-input-number v-else v-model="row.input.budgetAmount" :controls="false" :min="0" :max="1000000000" :precision="2" :disabled="!editable || !group.canEditBudgetAmount || (budget.balanceReserve && row.input.category === 'RiskReserve')" :aria-label="group.budgetLabel" /></td>
                <td v-if="showChanges" :class="{ 'pending-count': difference(row.input.category, row.budgetAmount) }">{{ money(difference(row.input.category, row.budgetAmount)) }}</td>
                <td>{{ ['RiskReserve', 'Logistics', 'Other'].includes(row.input.category) ? '—' : money(assessments.amounts[row.input.category] ?? null) }}
                  <small v-if="correctedCategories.has(row.input.category)" class="pdm-budget-correction-label">含采购纠偏</small>
                </td>
                <td class="budget-actual"><span v-if="budget.canViewActual === false && !group.canEditActualAmount">无权查看</span><el-input-number v-else v-model="row.input.actualAmount" :controls="false" :min="0" :max="1000000000" :precision="2" :disabled="!editable || !group.canEditActualAmount" :aria-label="group.actualLabel" /></td>
                <td :class="{ 'is-overrun': (remaining(row) ?? 0) < 0 }">{{ money(remaining(row)) }}</td>
                <td><span class="pdm-budget__alert" :data-status="usageAlert(row)">{{ alertName(usageAlert(row)) }}</span></td>
                <td><button v-if="budget.canAddNote || latestNote(row.input.category)" type="button" class="pdm-budget__note-preview" :title="latestNote(row.input.category) || '添加备注'" :disabled="saving || noteSaving" :aria-label="`${name(row.input.category)}备注`" @click="openNotes(row.input.category)">{{ latestNote(row.input.category) || '添加备注' }}</button><span v-else>—</span></td>
              </tr>
            </tbody>
            <tfoot><tr><th>合计</th><td v-if="canViewOriginalBudget" class="pdm-budget__original-amount">{{ money(total(group.rows.map(row => row.originalBudgetAmount))) }}</td>
              <template v-if="showChanges"><td class="addition-value">{{ budgetDelta(applicationBudgetTotal(comparison.added, group.labor)) }}</td><td>{{ money(applicationBudgetTotal(comparison.latest, group.labor)) }}</td></template>
              <td>{{ money(groupTotals(group.rows).budgetAmount) }}</td><td v-if="showChanges">—</td><td>{{ money(groupTotals(group.rows).assessmentAmount) }}</td><td>{{ money(groupTotals(group.rows).actualAmount) }}</td><td :class="{ 'is-overrun': (groupTotals(group.rows).remaining ?? 0) < 0 }">{{ money(groupTotals(group.rows).remaining) }}</td><td><span class="pdm-budget__alert" :data-status="usageAlert(groupTotals(group.rows))">{{ alertName(usageAlert(groupTotals(group.rows))) }}</span></td><td>—</td></tr></tfoot>
          </table>
        </div>
        </div>
      </section>
      <section v-if="budget.orders.length" class="pdm-panel pdm-budget__section">
        <header><h3>采购订单引用</h3></header>
        <div class="pdm-budget__scroll"><table><thead><tr><th>采购订单</th><th>行号</th><th>料号</th><th>名称</th><th>未税金额</th><th>费用分类</th></tr></thead><tbody>
          <tr v-for="order in budget.orders" :key="order.key"><td>{{ order.documentNumber }}</td><td>{{ order.lineNumber }}</td><td>{{ order.materialCode }}</td><td>{{ order.itemName }}</td><td>{{ money(order.amount) }}</td><td><el-select popper-class="pdm-budget-select-popper" v-model="orderCategories[order.key]" :disabled="!canEditOrderCategories" aria-label="订单费用分类"><el-option v-for="category in budgetCategories.filter(item => ['Standard', 'Nonstandard', 'Equipment'].includes(item.key))" :key="category.key" :value="category.key" :label="category.name" /></el-select></td></tr>
        </tbody></table></div>
      </section>
      </div>
    </template>
  </section>
</template>

<style scoped>
.pdm-budget__costs .pdm-budget__group > header > h3 { font-size:13px; }
.pdm-budget__costs .pdm-budget__note-preview { margin-inline: auto; }
.pdm-budget-correction-label { display:block; color:var(--pdm-muted); font-size:var(--pdm-font-size-caption); }
.pdm-budget :is(th,td) { text-align:center; vertical-align:middle; }
.budget-changes-summary { display:flex; align-items:center; flex-wrap:wrap; gap:8px 18px; padding:8px 12px; margin-bottom:10px; border-radius:8px; background:var(--pdm-theme-accent-soft); font-size:var(--pdm-font-size-body); font-variant-numeric:tabular-nums }
.budget-changes-summary button { margin-left:auto }
.pdm-budget .addition-value { color:var(--pdm-green); font-weight:600 }
.pdm-budget button.addition-value { border:0; padding:0; height:24px; background:none; cursor:pointer }
.pdm-budget button.addition-value:hover { text-decoration:underline }
.pdm-budget .pending-count { color:var(--pdm-orange) }
.pdm-budget .complete-budget { min-width:126px }
</style>
