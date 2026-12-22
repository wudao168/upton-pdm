<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { ProjectBudget, SettlementLine } from '../projectBudget'
import { uppercaseMoney } from '../projectBudget'
import ProjectApplicationSettlement from './ProjectApplicationSettlement.vue'
import { applicationSettlementError, newApplicationSettlementLine } from '../applicationSettlement'
import { saveProjectBonusRate, supplementProjectSettlement } from '../api'
import { ElMessage } from '../statusMessage'
const props = defineProps<{ budget: ProjectBudget; token?: string; busy?: boolean }>()
const emit = defineEmits<{ updated: [result: ProjectBudget]; saving: [value: boolean] }>()
const mode = ref<'settlement' | 'bonus' | null>(null)
const draft = ref<SettlementLine[]>([])
const canSupplement = computed(() => props.budget.canEditSettlement && props.budget.canViewSettlement && !lines.value.length)
const lines = computed(() => props.budget.settlementLines ?? [])
const percent = ref<number | null>(.5)
const saving = ref(false)
const money = (amount: number | null | undefined) => amount == null ? '—' : `¥ ${amount.toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`
const amount = (line: SettlementLine) => line.quantity == null || line.unitPrice == null ? null : Math.round(line.quantity * line.unitPrice * 100) / 100
const previewBonus = computed(() => props.budget.settlementAmount == null || percent.value == null ? null : props.budget.settlementAmount < 200000 ? 0 : Math.round(props.budget.settlementAmount * percent.value) / 100)
function open(value: 'settlement' | 'bonus') {
  if (props.busy || saving.value || (value === 'bonus' && !props.budget.canEditBonus) || (value === 'settlement' && !props.budget.canViewSettlement)) return
  percent.value = (props.budget.bonusRate ?? .005) * 100
  if (value === 'settlement' && canSupplement.value) draft.value = [newApplicationSettlementLine()]
  mode.value = value
}
async function saveSettlement() {
  if (!props.token || !canSupplement.value || saving.value || props.busy || mode.value !== 'settlement') return
  const error = applicationSettlementError(draft.value, true)
  if (error || !draft.value.length) return ElMessage.warning(error || '请填写结算明细。')
  const { projectId, rowVersion } = props.budget
  saving.value = true
  emit('saving', true)
  try {
    const saved = await supplementProjectSettlement(projectId, { lines: draft.value, expectedRowVersion: rowVersion }, props.token)
    if (projectId !== props.budget.projectId) return
    emit('updated', saved)
    mode.value = null
    ElMessage.success('项目结算已补录，奖金已按现有比例计算。')
  } catch {
    ElMessage.error('结算未能保存，请刷新项目预算，核对权限和最新结算记录后重试。')
  } finally {
    saving.value = false
    emit('saving', false)
  }
}
async function saveBonusRate() {
  if (!props.token || mode.value !== 'bonus' || !props.budget.canEditBonus || saving.value || props.busy || percent.value == null) return
  const projectId = props.budget.projectId
  saving.value = true; emit('saving', true)
  try {
    const result = await saveProjectBonusRate(projectId, { rate: percent.value / 100, expectedRowVersion: props.budget.rowVersion }, props.token)
    if (projectId === props.budget.projectId) { emit('updated', result); mode.value = null; ElMessage.success('已保存') }
  } catch (cause) { ElMessage.error(cause instanceof Error ? cause.message : '保存失败') }
  finally { saving.value = false; emit('saving', false) }
}
watch(() => props.budget.projectId, () => { mode.value = null })
</script>
<template>
  <article v-if="budget.canViewSettlement" class="pdm-budget__editable-card" role="button" tabindex="0" aria-label="结算金额明细" @click="open('settlement')" @keydown.enter="open('settlement')" @keydown.space.prevent="open('settlement')">
    <div class="pdm-budget__card-heading"><span>结算金额</span></div>
    <div class="pdm-budget__card-value"><strong>{{ money(budget.settlementAmount) }}</strong></div>
    <span class="pdm-budget__card-caption">{{ canSupplement ? '补录结算' : budget.settlementAmount == null ? '待补录' : uppercaseMoney(budget.settlementAmount).slice(3) }}</span>
  </article>
  <article :class="{ 'pdm-budget__editable-card': budget.canEditBonus }" :role="budget.canEditBonus ? 'button' : undefined" :tabindex="budget.canEditBonus ? 0 : undefined" :aria-label="budget.canEditBonus ? '项目奖金比例' : undefined" @click="open('bonus')" @keydown.enter="open('bonus')" @keydown.space.prevent="open('bonus')">
    <div class="pdm-budget__card-heading"><span>项目奖金</span></div>
    <div class="pdm-budget__card-value"><strong>{{ budget.bonusAmount == null ? '未确定' : money(budget.bonusAmount) }}</strong><strong v-if="budget.canEditBonus" class="pdm-budget__ratio" data-status="Material">{{ Number(((budget.bonusRate ?? .005) * 100).toFixed(4)) }}%</strong></div>
    <span class="pdm-budget__card-caption">
      <template v-if="budget.settlementAmount != null && budget.settlementAmount < 200000">结算金额不足20万元，奖金为0</template>
      <template v-else-if="budget.bonusAmount != null">{{ uppercaseMoney(budget.bonusAmount).slice(3) }}</template>
      <template v-else>—</template>
    </span>
  </article>
  <el-dialog :model-value="mode !== null" :title="mode === 'settlement' ? '结算金额明细' : '项目奖金'" :width="mode === 'settlement' ? '1000px' : '460px'" :close-on-click-modal="!saving" :close-on-press-escape="!saving" :show-close="!saving" @update:model-value="(value: boolean) => { if (!value) mode = null }">
    <template v-if="mode === 'settlement' && canSupplement">
      <p>确认后结算明细将锁定，并按现有比例计算项目奖金。请核对数量和单价。</p>
      <ProjectApplicationSettlement v-model="draft" :disabled="saving || busy" />
    </template>
    <template v-else-if="mode === 'settlement'">
      <p v-if="budget.settlementFromApplication || lines.length" class="pdm-budget__note-empty">{{ budget.settlementFromApplication ? '来源：已批准的立项申请' : '来源：项目结算记录' }}</p>
      <div class="pdm-budget__scroll pdm-settlement-table">
        <table>
          <colgroup><col style="width:6%" /><col style="width:26%" /><col style="width:8%" /><col style="width:10%" /><col style="width:15%" /><col style="width:16%" /><col style="width:19%" /></colgroup>
          <thead><tr><th>序号</th><th>委托工作内容</th><th>单位</th><th>数量</th><th>单价（元）</th><th>金额（元）</th><th>备注</th></tr></thead>
          <tbody>
            <tr v-for="(line, index) in lines" :key="index">
              <td>{{ index + 1 }}</td><td>{{ line.content || '—' }}</td><td>{{ line.unit || '—' }}</td><td>{{ line.quantity ?? '—' }}</td>
              <td>{{ money(line.unitPrice) }}</td><td>{{ money(amount(line)) }}</td><td>{{ line.note || '—' }}</td>
            </tr>
            <tr v-if="!lines.length"><td colspan="7">暂无结算明细</td></tr>
          </tbody>
          <tfoot><tr><th colspan="5">合计：{{ uppercaseMoney(budget.settlementAmount ?? null) }}</th><td>{{ money(budget.settlementAmount) }}</td><td></td></tr></tfoot>
        </table>
      </div>
    </template>
    <div v-else class="pdm-bonus-settings"><p>结算金额：{{ money(budget.settlementAmount) }}</p><label>奖金比例 <el-input-number v-model="percent" :controls="false" :min="0" :max="1" :precision="4" :disabled="!budget.canEditBonus || saving" aria-label="奖金比例" /> %</label><p>项目奖金：{{ money(previewBonus) }}</p><p class="pdm-budget__note-empty">结算金额低于200,000元时奖金为0；达到200,000元后按结算金额 × 奖金比例计算，默认0.5%，最高1%。</p></div>
    <template #footer><button class="pdm-secondary-action" :disabled="saving" @click="mode = null">关闭</button><button v-if="mode === 'settlement' && canSupplement" type="button" class="pdm-primary-action" data-pdm-primary :disabled="saving || busy" @click="saveSettlement">确认补录</button><button v-if="mode === 'bonus' && budget.canEditBonus" class="pdm-primary-action" :disabled="saving || busy || percent == null" @click="saveBonusRate">{{ saving ? '保存中…' : '保存' }}</button></template>
  </el-dialog>
</template>
