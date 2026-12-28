<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue'
import { saveProcurementReturn } from '../api'
import { previewPurchaseBalance, purchaseBalanceValue } from '../procurementMetrics'
import type { ProcurementReturnInput, ProcurementReturnLine, ProjectProcurementTrackingItem } from '../types'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{
  row: ProjectProcurementTrackingItem
  canEdit: boolean
  projectId: string
  token: string
}>()
const emit = defineEmits<{ close: []; saved: [] }>()
const labels: Record<ProcurementReturnLine['status'], string> = {
  None: '未登记', Pending: '待核实', Refund: '退货退款', Exchange: '退货换货', NoReturn: '无退货',
}
const lines = props.row.returnLines ?? []
const drafts = ref(lines.map(line => ({
  status: line.status,
  returned: String(line.returnedQuantity),
  replacement: String(line.confirmedReplacementQuantity),
  note: line.note ?? '',
})))
const selected = ref(Math.max(0, lines.findIndex(line => line.status === 'Pending')))
const line = computed(() => lines[selected.value])
const draft = computed(() => drafts.value[selected.value])
const editable = computed(() => props.canEdit && line.value?.canReview)
const saving = ref(false)
const error = ref('')
let closed = false
onBeforeUnmount(() => { closed = true })

const input = computed<ProcurementReturnInput | null>(() => {
  const item = line.value, form = draft.value
  if (!item || !form || form.status === 'None') return null
  return {
    organizationCode: item.organizationCode, materialCode: props.row.materialCode, poLineId: item.poLineId,
    evidenceKey: item.evidenceKey, reviewId: item.reviewId, status: form.status, note: form.note.trim(),
    returnedQuantity: form.status === 'NoReturn' ? 0 : form.returned === '' ? NaN : Number(form.returned),
    confirmedReplacementQuantity: form.status === 'Exchange' ? Number(form.replacement) : 0,
  }
})
const replacementPreview = computed(() => {
  const saved = line.value?.confirmedReplacementQuantity
  const next = input.value?.confirmedReplacementQuantity
  if (!editable.value || next == null || !Number.isFinite(next) || next === saved) return null
  return { text: `${saved} → ${next}`, title: `已保存 ${saved}，本次确认补发 ${next}` }
})
const quantityValidation = computed(() => {
  const data = input.value
  if (!data) return '请选择处理方式。'
  const { returnedQuantity: returned, confirmedReplacementQuantity: replacement } = data
  if (!Number.isFinite(returned) || returned < 0) return '请填写非负的累计退货数。'
  if (returned > line.value.purchaseQuantity) return `累计退货数不能超过原采购量 ${line.value.purchaseQuantity}。`
  if (['Refund', 'Exchange'].includes(data.status) && returned <= 0) return '退货数应大于 0。'
  if (data.status === 'Exchange' && (!Number.isFinite(replacement) || replacement <= 0 || replacement > returned))
    return '确认补发数应大于 0，且不能超过退货数。'
  if ([returned, replacement].some(qty => Number(qty.toFixed(9)) !== qty)) return '数量最多保留 9 位小数。'
  return ''
})
const preview = computed(() => editable.value && input.value && !quantityValidation.value
  ? previewPurchaseBalance(props.row, selected.value, input.value) : null)
const balance = computed(() => preview.value ?? props.row)
const excess = computed(() => !balance.value.returnReviewRequired && (balance.value.purchaseExcess ?? 0) > 0)
const validation = computed(() => {
  const data = input.value
  if (!data || quantityValidation.value) return quantityValidation.value
  if (data.status !== 'Pending' && !data.note) return '请填写单号或核实依据。'
  if (data.note.length > 500) return '核实依据不能超过 500 字。'
  return ''
})
async function save() {
  if (saving.value || !editable.value || validation.value || !input.value) return
  saving.value = true
  error.value = ''
  try {
    await saveProcurementReturn(props.projectId, input.value, props.token)
    if (!closed) emit('saved')
  } catch (cause) {
    if (!closed) error.value = userErrorMessage(cause instanceof Error ? cause.message : '保存失败，请核对采购记录后重试。')
  } finally { saving.value = false }
}
</script>

<template>
  <el-dialog :model-value="true" title="采购退货核实" width="min(520px, 94vw)" append-to-body
    :close-on-click-modal="false" :close-on-press-escape="!saving" :show-close="!saving" @close="emit('close')">
    <section class="procurement-return">
      <header><strong>{{ row.materialCode }} · {{ row.materialName }}</strong>
        <span aria-live="polite" :class="{ 'is-excess': excess }">
          {{ preview ? '保存后 ' : '' }}{{ excess ? '' : '补购缺口 ' }}{{ purchaseBalanceValue(balance) }}
        </span>
      </header>
      <p v-if="excess" class="is-excess">请核对未到货的采购单，保存核实不会自动撤单。</p>
      <p v-else>{{ balance.returnReviewRequired ? '请先核对采购和退货记录，核实前请勿据此下单。' : '按发布需求和有效采购量计算，库存不自动抵扣。' }}</p>
      <p v-if="row.returnReviewRequired && !lines.some(item => item.canReview)" role="alert">
        退货信息待核实，请核对原采购单行和入库冲回记录后刷新。
      </p>
      <template v-if="line && draft">
        <label>采购单行
          <select v-model="selected" aria-label="采购单行" :disabled="saving" @change="error = ''">
            <option v-for="(item, i) in lines" :key="i" :value="i">
              {{ item.poNumber }} · 第 {{ item.lineNumber }} 行 · 组织 {{ item.organizationCode }} · {{ labels[item.status] }}
            </option>
          </select>
        </label>
        <dl>
          <div><dt>购买数</dt><dd>{{ line.purchaseQuantity }}</dd></div>
          <div><dt>正向入库</dt><dd>{{ line.receivedQuantity }}</dd></div>
          <div><dt>{{ line.status === 'Pending' ? '待核实退货' : '累计退货' }}</dt><dd>{{ line.returnedQuantity }}</dd></div>
          <div><dt>确认补发</dt><dd :title="replacementPreview?.title" aria-live="polite">{{ replacementPreview?.text ?? line.confirmedReplacementQuantity }}</dd></div>
        </dl>
        <form v-if="editable" id="procurement-return-form" @submit.prevent="save" @input="error = ''">
          <label>处理方式
            <select v-model="draft.status" aria-label="处理方式" :disabled="saving">
              <option disabled value="None">请选择</option>
              <option value="Pending">待核实</option>
              <option value="Refund">退货退款，不补发</option>
              <option value="Exchange">退货换货，确认补发</option>
              <option value="NoReturn">已核实无退货</option>
            </select>
          </label>
          <label v-if="draft.status !== 'NoReturn' && draft.status !== 'None'">累计退货数
            <input v-model="draft.returned" aria-label="累计退货数" type="number" min="0" step="any" :disabled="saving" />
          </label>
          <label v-if="draft.status === 'Exchange'">累计确认补发数
            <input v-model="draft.replacement" aria-label="累计确认补发数" type="number" min="0" step="any" :disabled="saving" />
          </label>
          <label>核实依据
            <textarea v-model="draft.note" aria-label="核实依据" maxlength="500" rows="3" :disabled="saving" placeholder="填写退货单号或供应商确认记录等" />
          </label>
          <p v-if="error || validation" :role="error ? 'alert' : 'status'">{{ error || validation }}</p>
        </form>
        <p v-else>核实依据　{{ line.note || '—' }}</p>
      </template>
    </section>
    <template #footer>
      <button type="button" class="pdm-secondary-action" :disabled="saving" @click="emit('close')">{{ editable ? '取消' : '关闭' }}</button>
      <button v-if="editable" type="submit" form="procurement-return-form" class="pdm-primary-action"
        :disabled="saving || !!validation">{{ saving ? '保存中…' : '保存核实' }}</button>
    </template>
  </el-dialog>
</template>

<style scoped>
.procurement-return, .procurement-return form { display: grid; gap: 12px; font-size: var(--pdm-font-size-body); color: var(--pdm-text); }
.procurement-return header { display: flex; flex-wrap: wrap; gap: 8px; justify-content: space-between; }
.procurement-return .is-excess { color: var(--pdm-orange); font-weight: 600; }
.procurement-return label { display: grid; grid-template-columns: 8em minmax(0, 1fr); align-items: center; gap: 8px; }
.procurement-return :is(select,input,textarea) { min-width: 0; width: 100%; box-sizing: border-box; font: inherit; color: inherit; background: var(--pdm-surface); border: 1px solid var(--pdm-container-border, var(--pdm-border)); }
.procurement-return :is(select,input) { height: 28px; border-radius: 999px; padding: 0 8px; }
.procurement-return textarea { height: auto; min-height: calc(4.5em + 14px); line-height: 1.5; padding: 6px 8px; resize: vertical; border-radius: 8px; }
.procurement-return dl { display: grid; grid-template-columns: repeat(auto-fit,minmax(78px,1fr)); gap: 6px; padding: 10px; border-radius: 8px; margin: 0; background: var(--pdm-surface-muted); }
.procurement-return dt { color: var(--pdm-muted); }
.procurement-return dd { font-weight: 600; margin: 4px 0 0; overflow-wrap: anywhere; }
.procurement-return p { margin: 0; overflow-wrap: anywhere; }
.procurement-return [role="alert"] { color: var(--pdm-danger, var(--pdm-red)); }
.procurement-return [role="status"] { color: var(--pdm-muted); }
</style>
