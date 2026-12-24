<script setup lang="ts">
import { compareProjectCodesAscending } from '../projectOrder'
import PersonName from './PersonName.vue'
import QuantityInputNumber from './QuantityInputNumber.vue'
import { computed, ref, watch } from 'vue'
import { Plus, Save, ArrowLeft, Trash2 } from '@lucide/vue'
import { saveBudgetAssessment, saveAssessmentLaborRates } from '../api'
import { assessmentItemTotal, assessmentLineTotal, assessmentSum, budgetCategories, uppercaseMoney } from '../projectBudget'
import type { AssessmentDirectory, AssessmentGroup, AssessmentItem, AssessmentSheet, BudgetPurchaseCorrectionInput, ProjectBudget } from '../projectBudget'
import BudgetNotesDialog from './BudgetNotesDialog.vue'
import { ElMessage } from '../statusMessage'
import { ElMessageBox } from 'element-plus'
import { useUserDisplayName } from '../userDisplay'
import { userErrorMessage } from '../userErrorMessage'
const props = defineProps<{ directory: AssessmentDirectory; token?: string }>()
const emit = defineEmits<{ saved: [directory: AssessmentDirectory]; dirty: [value: boolean]; noteAdded: [result: ProjectBudget] }>()
const displayUserName = useUserDisplayName()
const noteProjectId = ref<string | null>(null)
const noteSaving = ref(false)
const noteSheet = computed(() => props.directory.sheets.find(item => item.projectId === noteProjectId.value))
const latestNote = (sheet: AssessmentSheet) => sheet.notes?.at(-1)?.content ?? ''
const selected = ref<string | null>(null)
const draft = ref<AssessmentGroup[]>([])
const editedPrices = ref<Record<string, number | null>>({})
const defaultQuantityItems = ref(new Set<string>())
const saving = ref(false)
const ratesVisible = ref(false)
const ratesDraft = ref<Record<string, number | null>>({})
const laborCategories = budgetCategories.filter(item => item.labor)
function openRates() {
  ratesDraft.value = Object.fromEntries(laborCategories.map(item => [item.key, props.directory.laborRates?.[item.key] ?? null]))
  ratesVisible.value = true
}
async function saveRates() {
  if (!props.token || !props.directory.ratesProjectId || !props.directory.canEditLaborRates) return
  saving.value = true
  try {
    const result = await saveAssessmentLaborRates(props.directory.ratesProjectId, { rates: ratesDraft.value, expectedRowVersion: props.directory.ratesRowVersion ?? 0 }, props.token)
    ratesVisible.value = false; emit('saved', result); ElMessage.success('工时单价已保存')
  } catch (cause) { ElMessage.error(cause instanceof Error ? cause.message : '工时单价保存失败') }
  finally { saving.value = false }
}
function selectLaborType(item: AssessmentGroup['items'][number]) {
  item.unitPrice = props.directory.laborRates?.[item.laborCategory ?? ''] ?? null
}
const sheet = computed(() => props.directory.sheets.find(item => item.projectId === selected.value))
const editable = computed(() => !!sheet.value?.canEdit && !saving.value)
const detailsDirty = computed(() => !!sheet.value?.canEdit && JSON.stringify(draft.value) !== JSON.stringify(sheet.value.groups))
const correctionKey = (group: AssessmentGroup, item: AssessmentItem) => `${group.id}/${item.id}`
function correctedPrice(group: AssessmentGroup, item: AssessmentItem) {
  const key = correctionKey(group, item)
  return key in editedPrices.value ? editedPrices.value[key] ?? null : item.purchaseCorrection?.unitPrice ?? null
}
function updateCorrection(group: AssessmentGroup, item: AssessmentItem, price?: number | null) {
  const key = correctionKey(group, item)
  if ((price ?? null) === (item.purchaseCorrection?.unitPrice ?? null)) delete editedPrices.value[key]
  else editedPrices.value[key] = price ?? null
}
const purchaseCorrections = computed<BudgetPurchaseCorrectionInput[]>(() => sheet.value?.canCorrectPurchasePrices
  ? draft.value.filter(group => group.category !== 'Labor').flatMap(group => group.items
    .filter(item => correctionKey(group, item) in editedPrices.value)
    .map(item => ({ groupId: group.id, itemId: item.id, unitPrice: correctedPrice(group, item) }))) : [])
const dirty = computed(() => detailsDirty.value || purchaseCorrections.value.length > 0)
watch(dirty, value => emit('dirty', value))
watch(() => props.directory, () => { if (sheet.value) open(sheet.value.projectId); else selected.value = null })
const groupTotal = (group: AssessmentGroup) => assessmentSum(group.items.map(item => group.category === 'Labor'
  ? assessmentLineTotal(item.quantity, item.unitPrice) : assessmentItemTotal(item)))
const quantityFor = (group: AssessmentGroup, item: AssessmentItem) => group.category !== 'Labor' && defaultQuantityItems.value.has(item.id) ? 1 : item.quantity
function updateQuantity(item: AssessmentItem, quantity?: number | null) {
  defaultQuantityItems.value.delete(item.id)
  item.quantity = quantity ?? null
}
const lineTotal = (group: AssessmentGroup, item: AssessmentItem) => assessmentLineTotal(quantityFor(group, item),
  (group.category === 'Labor' ? null : correctedPrice(group, item)) ?? item.unitPrice)
const draftTotal = (group: AssessmentGroup) => assessmentSum(group.items.map(item => lineTotal(group, item)))
const hasMaterialGroups = computed(() => draft.value.some(group => group.category !== 'Labor'))
const money = (amount: number | null) => amount == null ? '—' : `¥ ${amount.toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`
const assessmentRows = computed(() => props.directory.sheets
  .map(item => ({
    ...item,
    materialTotal: assessmentSum(item.groups.filter(group => group.category !== 'Labor').map(groupTotal)),
    laborTotal: assessmentSum(item.groups.filter(group => group.category === 'Labor').map(groupTotal)),
  }))
  .sort((left, right) => compareProjectCodesAscending(left.projectCode, right.projectCode)))
const materialTotal = computed(() => assessmentSum(assessmentRows.value.map(item => item.materialTotal)))
const laborTotal = computed(() => assessmentSum(assessmentRows.value.map(item => item.laborTotal)))
const categories = [{ key: 'Standard', name: '标准件' }, { key: 'Nonstandard', name: '非标件' }, { key: 'Equipment', name: '外购设备' }, { key: 'Labor', name: '人工成本' }]
const groupNamePresets = [
  '控制部分', '气动部分', '工装部分', '测试部分', '软件部分', '输送系统',
  '送料单元', '拧紧单元', '压装单元', '涂胶单元', '焊接单元',
].map(value => ({ value }))
function suggestGroupNames(query: string) {
  const keyword = query.trim()
  return groupNamePresets.filter(option => option.value.includes(keyword))
}
function open(id: string) { selected.value = id; draft.value = JSON.parse(JSON.stringify(sheet.value!.groups)); editedPrices.value = {}; defaultQuantityItems.value.clear() }
async function back() {
  if (dirty.value) { try { await ElMessageBox.confirm('返回列表将放弃未保存修改。', '返回评估列表', { confirmButtonText: '放弃并返回', cancelButtonText: '继续编辑', type: 'warning' }) } catch { return } }
  selected.value = null; draft.value = []; editedPrices.value = {}; defaultQuantityItems.value.clear(); emit('dirty', false)
}
function newId() {
  const bytes = crypto.getRandomValues(new Uint8Array(16))
  bytes[6] = (bytes[6]! & 15) | 64; bytes[8] = (bytes[8]! & 63) | 128
  const hex = Array.from(bytes, value => value.toString(16).padStart(2, '0')).join('')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
}
function addGroup() { draft.value.push({ id: newId(), name: '', category: 'Standard', laborCategory: null, items: [] }) }
function addItem(group: AssessmentGroup) {
  const id = newId()
  defaultQuantityItems.value.add(id)
  group.items.push({ id, name: '', model: null, brand: null, note: null, quantity: null, unitPrice: null })
}
async function removeGroup(index: number) { try { await ElMessageBox.confirm('删除该分组及其明细？', '删除分组', { type: 'warning' }); draft.value.splice(index, 1) } catch { /* User cancelled. */ } }
async function save() {
  if (!props.token || !sheet.value || saving.value || !dirty.value) return
  saving.value = true
  try {
    // 仅在物料已命名时保存默认数量，空白占位行仍由服务端按原规则过滤。
    const groups = detailsDirty.value ? draft.value.map(group => ({ ...group, items: group.items.map(item =>
      defaultQuantityItems.value.has(item.id) && item.name?.trim() ? { ...item, quantity: quantityFor(group, item) } : item) })) : undefined
    const result = await saveBudgetAssessment(sheet.value.projectId, { expectedRowVersion: sheet.value.rowVersion,
      groups, purchaseCorrections: purchaseCorrections.value.length ? purchaseCorrections.value : undefined }, props.token)
    emit('dirty', false); emit('saved', result); ElMessage.success('评估已保存')
  } catch (cause) { ElMessage.error(userErrorMessage(cause instanceof Error ? cause.message : '评估保存失败')) }
  finally { saving.value = false }
}
function correctionTitle(item: AssessmentItem) {
  const correction = item.purchaseCorrection
  if (!correction) return undefined
  const change = (price: number | null) => price == null ? '未设置' : money(price)
  return `${displayUserName(correction.updatedBy)} · ${new Date(correction.updatedAt).toLocaleString('zh-CN')} · ${change(correction.previousUnitPrice)} → ${change(correction.unitPrice)}`
}
</script>
<template>
  <section class="pdm-panel pdm-budget-assessment">
    <BudgetNotesDialog v-if="noteSheet" :model-value="noteProjectId !== null" :project-id="noteSheet.projectId" category="Assessment" :title="`${noteSheet.projectCode}评估备注`" :notes="noteSheet.notes ?? []" :row-version="noteSheet.rowVersion" :can-add-note="noteSheet.canAddNote" :token="token" :busy="saving" @update:model-value="value => { if (!value) noteProjectId = null }" @added="emit('noteAdded', $event)" @saving="noteSaving = $event" />
    <el-dialog v-if="directory.canEditLaborRates" v-model="ratesVisible" title="工时单价设置" width="460px" :close-on-click-modal="!saving">
      <p class="pdm-budget__rates-scope">所有项目共用</p>
      <div class="pdm-budget__scroll"><table><thead><tr><th>人工类型</th><th>工时单价（元/人天）</th></tr></thead><tbody><tr v-for="category in laborCategories" :key="category.key"><td>{{ category.name }}</td><td><el-input-number v-model="ratesDraft[category.key]" :controls="false" :min="0" :max="1000000000" :precision="2" :disabled="saving" :aria-label="`${category.name}工时单价`" /></td></tr></tbody></table></div>
      <template #footer><button class="pdm-secondary-action" :disabled="saving" @click="ratesVisible = false">取消</button><button class="pdm-primary-action" :disabled="saving" @click="saveRates">保存单价</button></template>
    </el-dialog>
    <template v-if="!sheet">
      <header><h3>预算评估</h3><button v-if="directory.canEditLaborRates" class="pdm-secondary-action" :disabled="saving" @click="openRates">工时单价设置</button></header>
      <div class="pdm-budget__scroll"><table class="pdm-budget-assessment__list"><colgroup><col style="width:9%" /><col style="width:18%" /><col style="width:9%" /><col style="width:12%" /><col style="width:12%" /><col style="width:15%" /><col style="width:16%" /><col style="width:9%" /></colgroup><thead><tr><th>项目号</th><th>项目名称</th><th>主设计</th><th>物料成本</th><th>人工成本</th><th>备注</th><th>更新时间</th><th>操作</th></tr></thead><tbody>
        <tr v-for="item in assessmentRows" :key="item.projectId" tabindex="0" :aria-label="`打开${item.projectCode}预算评估`" @click.stop="open(item.projectId)" @keydown.enter.self="open(item.projectId)" @keydown.space.self.prevent="open(item.projectId)"><td :title="item.projectCode">{{ item.projectCode }}</td><td :title="item.projectName">{{ item.projectName }}</td><td><PersonName :name="item.designLead ? item.designLead.split('、').map(value => displayUserName(value)).join('、') : '待分配'" /></td><td>{{ money(item.materialTotal) }}</td><td>{{ money(item.laborTotal) }}</td><td><button v-if="item.canAddNote || latestNote(item)" class="pdm-budget__note-preview" :aria-label="`${item.projectCode}评估备注`" :title="latestNote(item) || '添加备注'" :disabled="saving || noteSaving" @click.stop="noteProjectId = item.projectId" @keydown.stop>{{ latestNote(item) || '添加备注' }}</button><span v-else>—</span></td><td>{{ item.updatedAt ? new Date(item.updatedAt).toLocaleString('zh-CN') : '—' }}</td><td><button class="pdm-text-action" @click.stop="open(item.projectId)">{{ item.canEdit || item.canCorrectPurchasePrices ? '编辑评估' : '查看评估' }}</button></td></tr>
      </tbody><tfoot><tr><th colspan="3">汇总</th><td>{{ money(materialTotal) }}</td><td>{{ money(laborTotal) }}</td><td colspan="3">合计：{{ money(assessmentSum([materialTotal, laborTotal])) }}</td></tr></tfoot></table></div>
    </template>
    <template v-else>
      <header><div class="pdm-assessment-title"><h3>{{ sheet.projectCode }} · {{ sheet.projectName }}</h3><button v-if="sheet.canAddNote || latestNote(sheet)" class="pdm-budget__note-preview" :aria-label="`${sheet.projectCode}评估备注`" :title="latestNote(sheet) || '添加备注'" :disabled="saving || noteSaving" @click="noteProjectId = sheet.projectId">{{ latestNote(sheet) || '添加备注' }}</button></div><div class="pdm-budget__actions"><button v-if="directory.canEditLaborRates" class="pdm-secondary-action" :disabled="saving || dirty" @click="openRates">工时单价设置</button><button class="pdm-secondary-action" :disabled="saving" @click="back"><ArrowLeft :size="14" />返回列表</button><button v-if="sheet.canEdit" class="pdm-secondary-action" :disabled="saving" @click="addGroup"><Plus :size="14" />添加分组</button><button v-if="sheet.canEdit || sheet.canCorrectPurchasePrices" class="pdm-primary-action" :disabled="saving || noteSaving || !dirty" @click="save"><Save :size="14" />{{ saving ? '保存中…' : '保存评估' }}</button></div></header>
      <section v-for="(group, index) in draft" :key="group.id" class="pdm-assessment-group">
        <header class="pdm-assessment-group-header">
          <div class="pdm-assessment-group-fields">
            <el-autocomplete v-model="group.name" :disabled="!editable" :fetch-suggestions="suggestGroupNames" :debounce="0"
              placeholder="选择或输入分组名称" maxlength="100" aria-label="分组名称" popper-class="pdm-assessment-name-suggestions" />
            <el-select v-model="group.category" :disabled="!editable" aria-label="分组类型" popper-class="pdm-budget-select-popper">
              <el-option v-for="category in categories" :key="category.key" :label="category.name" :value="category.key" />
            </el-select>
          </div>
          <div v-if="sheet.canEdit" class="pdm-budget__actions pdm-assessment-group-actions">
            <button class="pdm-secondary-action" :disabled="saving" @click="addItem(group)"><Plus :size="14" />添加明细</button>
            <button class="pdm-danger-action" :disabled="saving" @click="removeGroup(index)"><Trash2 :size="14" />删除分组</button>
          </div>
        </header>
        <div class="pdm-budget__scroll"><table :class="{ 'pdm-assessment-material-prices': group.category !== 'Labor' }"><thead><tr><th>名称</th><th>{{ group.category === 'Labor' ? '人工类型' : '型号' }}</th><th>品牌</th><th>备注</th><th>{{ group.category === 'Labor' ? '工时（人/天）' : '数量' }}</th><th>{{ group.category === 'Labor' ? '工时单价（元）' : '单价（未税）' }}</th><th v-if="group.category !== 'Labor'" class="pdm-assessment-correction">采购纠偏单价（未税）</th><th>{{ group.category === 'Labor' ? '总价（元）' : '总价（未税）' }}</th><th v-if="sheet.canEdit">操作</th></tr></thead><tbody><tr v-for="(item, itemIndex) in group.items" :key="item.id">
          <td><el-input v-model="item.name" :disabled="!editable" maxlength="200" aria-label="明细名称" /></td><td><el-select v-if="group.category === 'Labor'" v-model="item.laborCategory" popper-class="pdm-budget-select-popper" :disabled="!editable" placeholder="选择人工类型" aria-label="人工类型" @change="selectLaborType(item)"><el-option v-for="category in laborCategories" :key="category.key" :label="category.name" :value="category.key" /></el-select><el-input v-else v-model="item.model" :disabled="!editable" maxlength="200" aria-label="型号" /></td><td><el-input v-model="item.brand" :disabled="!editable" maxlength="200" aria-label="品牌" /></td><td><el-input v-model="item.note" :disabled="!editable" maxlength="500" aria-label="明细备注" /></td><td><QuantityInputNumber :is-quantity="group.category !== 'Labor'" :model-value="quantityFor(group, item)" @update:model-value="updateQuantity(item, $event)" :disabled="!editable" :controls="false" :min="0" :max="1000000" :precision="2" :aria-label="group.category === 'Labor' ? '评估工时' : '评估数量'" /></td><td><span v-if="group.category === 'Labor'">{{ item.unitPrice == null ? '未设置' : item.unitPrice.toFixed(2) }}</span><el-input-number v-else v-model="item.unitPrice" :disabled="!editable" :controls="false" :min="0" :max="1000000000" :precision="2" aria-label="评估单价" /></td>
          <td v-if="group.category !== 'Labor'" class="pdm-assessment-correction">
            <el-input-number v-if="sheet.canCorrectPurchasePrices" :model-value="correctedPrice(group, item)"
              :controls="false" :min="0" :max="1000000000" :precision="2" :disabled="saving"
              placeholder="请输入未税单价" aria-label="采购纠偏未税单价" :title="correctionTitle(item)"
              @update:model-value="updateCorrection(group, item, $event)" />
            <span v-else :title="correctionTitle(item)">{{ money(correctedPrice(group, item)) }}</span>
          </td>
          <td>{{ money(lineTotal(group, item)) }}</td><td v-if="sheet.canEdit"><button class="pdm-text-action is-danger" :disabled="saving" @click="group.items.splice(itemIndex, 1)">删除</button></td>
        </tr><tr v-if="!group.items.length"><td :colspan="7 + Number(sheet.canEdit) + Number(group.category !== 'Labor')">暂无评估明细</td></tr></tbody><tfoot><tr><th>分组小计</th><td :colspan="group.category === 'Labor' ? 5 : 6" class="pdm-assessment-subtotal-uppercase">{{ uppercaseMoney(draftTotal(group)) }}</td><td>{{ money(draftTotal(group)) }}</td><td v-if="sheet.canEdit"></td></tr></tfoot></table></div>
      </section>
      <footer class="pdm-assessment-total"><div class="pdm-budget__scroll"><table aria-label="评估合计（未税）" :class="{ 'pdm-assessment-material-prices': hasMaterialGroups }"><colgroup><col v-for="column in (7 + Number(sheet.canEdit) + Number(hasMaterialGroups))" :key="column" /></colgroup><tbody><tr><td :colspan="hasMaterialGroups ? 6 : 5" aria-hidden="true"></td><th scope="row">评估合计（未税）</th><td class="pdm-assessment-total__amount"><strong>{{ money(assessmentSum(draft.map(draftTotal))) }}</strong></td><td v-if="sheet.canEdit" aria-hidden="true"></td></tr></tbody></table></div></footer>
    </template>
  </section>
</template>

<style scoped>
.pdm-assessment-group-header { justify-content:space-between; flex-wrap:wrap; gap:var(--pdm-control-gap,5px); }
.pdm-assessment-group-fields {
  display:grid; grid-template-columns:minmax(0,1fr) 120px; align-items:center;
  flex:0 1 325px; min-width:0; gap:var(--pdm-control-gap,5px);
}
.pdm-assessment-group-fields > :is(.el-autocomplete,.el-select),
.pdm-assessment-group-fields :deep(.el-autocomplete .el-input) { width:100%; min-width:0; }
.pdm-assessment-group-header > .pdm-assessment-group-actions {
  display:grid; grid-auto-flow:column; grid-auto-columns:max-content; flex:0 0 auto; margin-inline-start:auto;
}
.pdm-budget-assessment > .pdm-assessment-total { padding:0; }
.pdm-assessment-total .pdm-budget__scroll { border-color:transparent; }
.pdm-assessment-total table { min-width:900px; table-layout:fixed; }
.pdm-assessment-total :is(td,th) { border:0; background:transparent; padding:12px 6px; }
.pdm-assessment-total__amount strong { white-space:nowrap; }
.pdm-budget__scroll .pdm-assessment-material-prices { min-width:1000px; }
.pdm-assessment-correction { min-width:135px; }
.pdm-assessment-correction .el-input-number { width:100%; }
:global(.pdm-assessment-name-suggestions li) { font-size:var(--pdm-font-size-body); }
:deep(td .el-select__wrapper) { position:relative; padding-inline:24px !important; }
:deep(td .el-select__suffix) { position:absolute; right:8px; }
:deep(td .el-select__selection) { justify-content:center !important; }
:deep(td .el-select__selected-item), :deep(td .el-select__input), :deep(td .el-input__inner) { text-align:center !important; }
:deep(th), :deep(td) { text-align: center; vertical-align: middle; }
</style>
