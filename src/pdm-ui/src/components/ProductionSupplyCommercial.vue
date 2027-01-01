<script setup lang="ts">
import { reactive, watch } from 'vue'
import type { SupplyCommercial, SupplyPrice } from '../productionSupply'
import { PdmDatePicker } from '../datePickers'
import SupplyDetailTable from './SupplyDetailTable.vue'

const props = defineProps<{ commercial: SupplyCommercial; statuses: string[]; taxModes: string[]; paymentTypes: string[]; canEdit: boolean; canRegister: boolean; saving: boolean;
  commit: (action: string, input: Record<string, unknown>) => Promise<boolean> }>()
const quoteFields = [
  ['target', '目标价'], ['firstQuote', '首次报价'], ['finalPrice', '最终采购价'],
  ['historicalPrice', '历史采购价'], ['freight', '运费'],
] as const
const installmentFields = [
  ['advance', '预付款'], ['arrival', '到货款'], ['acceptance', '验收款'], ['retention', '质保金'],
] as const
const draft = reactive<{ [K in keyof SupplyPrice]?: SupplyPrice[K] | '' }>({})
watch(() => props.commercial.price, price => {
  for (const name of Object.keys(draft) as (keyof SupplyPrice)[]) delete draft[name]
  Object.assign(draft, price)
}, { immediate: true })
const money = (value?: number | null) => value == null ? '—' : value.toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
const sections = [
  { key: 'Payment', title: '付款记录', reference: '类型', day: '付款日期', button: '登记付款' },
  { key: 'Invoice', title: '发票记录', reference: '发票号', day: '开票日期', button: '登记发票' },
] as const
const finance = reactive({
  Payment: { reference: '预付款', amount: '' as number | '', date: '', note: '' },
  Invoice: { reference: '', amount: '' as number | '', date: '', note: '' },
})
function savePrice() {
  const price = Object.fromEntries(Object.entries(draft).map(([key, value]) => [key, value === '' ? null : value]))
  return props.commit('Price', { price })
}
async function register(key: 'Payment' | 'Invoice') {
  if (await props.commit(key, { finance: { ...finance[key] } })) {
    Object.assign(finance[key], { reference: key === 'Payment' ? '预付款' : '', amount: '', date: '', note: '' })
  }
}
</script>

<template>
  <form class="supply-fields" @submit.prevent="savePrice">
    <fieldset class="supply-field-group">
      <legend>报价与税费</legend>
      <div class="supply-field-grid">
        <label>含税方式<select v-model="draft.taxMode" :disabled="!canEdit"><option :value="null">请选择</option><option v-for="mode in taxModes" :key="mode">{{ mode }}</option></select></label>
        <label>税率<input v-model="draft.taxRate" type="number" min="0" max="1" step="0.000001" placeholder="如 0.13" :readonly="!canEdit"></label>
        <label v-for="[key, caption] in quoteFields" :key="key">{{ caption }}
          <input v-model="draft[key]" type="number" min="0" max="999999999" step="0.000001" :readonly="!canEdit">
        </label>
      </div>
    </fieldset>
    <fieldset class="supply-field-group">
      <legend>合同与付款计划</legend>
      <div class="supply-field-grid">
        <label class="supply-field-wide">合同号<input v-model="draft.contractNumber" maxlength="80" :readonly="!canEdit"></label>
        <label class="supply-field-wide">付款条件<input v-model="draft.paymentTerms" maxlength="500" :readonly="!canEdit"></label>
        <label v-for="[key, caption] in installmentFields" :key="key">{{ caption }}
          <input v-model="draft[key]" type="number" min="0" max="999999999" step="0.000001" :readonly="!canEdit">
        </label>
      </div>
    </fieldset>
    <fieldset class="supply-field-group">
      <legend>流程与结算</legend>
      <div class="supply-field-grid">
        <label class="supply-field-wide">流程状态<select v-model="draft.status" :disabled="!canEdit"><option :value="null">请选择</option><option v-for="stage in statuses" :key="stage">{{ stage }}</option></select></label>
        <label>付款<input :value="commercial.paymentStatus" :title="commercial.paymentStatus" readonly></label>
        <label>发票<input :value="commercial.invoiceStatus" :title="commercial.invoiceStatus" readonly></label>
        <label class="supply-check supply-field-wide"><input v-model="draft.deferredPricing" type="checkbox" :disabled="!canEdit">事后定价</label>
        <div v-if="canEdit" class="supply-form-footer supply-field-wide"><button :disabled="saving" data-pdm-primary>保存价格</button></div>
      </div>
    </fieldset>
  </form>
  <p class="supply-finance-totals">
    <span>应付金额 {{ money(commercial.payable) }}</span>
    <span>已登记付款 {{ money(commercial.paid) }}</span>
    <span>已登记发票 {{ money(commercial.invoiced) }}</span>
    <span>降本金额 {{ money(commercial.savings) }}</span>
    <span>未定价金额 {{ money(commercial.unpricedAmount) }}</span>
  </p>
  <div class="supply-finance-ledgers">
    <section v-for="part in sections" :key="part.key" class="supply-detail-section supply-finance-ledger">
      <h3>{{ part.title }}</h3>
      <SupplyDetailTable :columns="[part.reference, '金额', part.day, '备注', '登记人']"
        :empty="!(part.key === 'Payment' ? commercial.payments : commercial.invoices).length" :min-width="440">
        <tr v-for="entry in (part.key === 'Payment' ? commercial.payments : commercial.invoices)" :key="entry.id">
          <td>{{ entry.reference }}</td><td>{{ money(entry.amount) }}</td><td>{{ entry.date }}</td><td>{{ entry.note || '—' }}</td><td>{{ entry.actor }}</td>
        </tr>
      </SupplyDetailTable>
      <form v-if="canRegister" class="supply-editor supply-finance-editor" @submit.prevent="register(part.key)">
        <label class="supply-finance-reference">{{ part.reference }}
          <select v-if="part.key === 'Payment'" v-model="finance.Payment.reference"><option v-for="item in paymentTypes" :key="item">{{ item }}</option></select>
          <input v-else v-model="finance.Invoice.reference" required maxlength="100">
        </label>
        <label class="supply-finance-amount">金额<input v-model="finance[part.key].amount" type="number" step="0.01" min="0.01" required></label>
        <label class="supply-finance-date">{{ part.day }}<PdmDatePicker v-model="finance[part.key].date" type="date" value-format="YYYY-MM-DD" /></label>
        <label class="supply-finance-note">备注<input v-model="finance[part.key].note" maxlength="500"></label>
        <button :disabled="saving" data-pdm-primary>{{ part.button }}</button>
      </form>
    </section>
  </div>
  <section v-if="commercial.priceHistory?.length">
    <h3>采购价变动记录</h3>
    <SupplyDetailTable :columns="['原最终采购价', '新最终采购价', '原历史采购价', '新历史采购价', '登记人', '时间']" :min-width="720">
      <tr v-for="(record, i) in [...commercial.priceHistory].reverse()" :key="i">
        <td>{{ record.previous ?? '—' }}</td><td>{{ record.current ?? '—' }}</td>
        <td>{{ record.previousHistorical ?? '—' }}</td><td>{{ record.currentHistorical ?? '—' }}</td><td>{{ record.actor }}</td>
        <td>{{ new Date(record.at).toLocaleString('zh-CN', { hour12: false }) }}</td>
      </tr>
    </SupplyDetailTable>
  </section>
</template>
