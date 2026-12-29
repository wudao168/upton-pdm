<script setup lang="ts">
import { computed, ref } from 'vue'
import { Plus, Upload } from '@lucide/vue'
import { submitBudgetAddition } from '../api'
import { ElMessage } from '../statusMessage'
import { applicationBudgetTotal, budgetComparison, budgetDelta, budgetDifference, budgetMoney, type ApplicationBudgetAmounts } from '../applicationBudget'
import { budgetCategories, type BudgetAddition, type BudgetAdditionView } from '../projectBudget'
import BudgetAdditionHistory from './BudgetAdditionHistory.vue'

const props = defineProps<{ applicationId: string; token: string; original?: ApplicationBudgetAmounts | null; changes: BudgetAdditionView }>()
const emit = defineEmits<{ updated: [changes: BudgetAdditionView] }>()
const comparison = computed(() => budgetComparison(props.original ?? {}, props.changes.entries))
const latest = computed(() => applicationBudgetTotal(comparison.value.latest))
const history = ref(false), historyCategory = ref('')
const editing = ref(false), saving = ref(false)
const reversed = ref<BudgetAddition>()
const category = ref(''), amount = ref<number | null>(null), reason = ref(''), file = ref<File>()
const error = ref('')
const groups = [
  { title: '物料成本', labor: false, items: budgetCategories.filter(c => !c.labor) },
  { title: '人工成本', labor: true, items: budgetCategories.filter(c => c.labor) },
]
const delta = computed(() => reversed.value ? -reversed.value.amount : amount.value ?? 0)
function showHistory(key = '') {
  historyCategory.value = key
  history.value = true
}
function edit(entry?: BudgetAddition) {
  if (!props.changes.canAdd || saving.value) return
  history.value = false
  reversed.value = entry
  category.value = entry?.category ?? ''
  amount.value = entry?.amount ?? null
  reason.value = error.value = ''
  file.value = undefined
  editing.value = true
}
function chooseFile(event: Event) {
  const input = event.target as HTMLInputElement
  const picked = input.files?.[0]
  input.value = ''
  if (!picked) return
  if (!picked.size || picked.size > 10 * 1024 * 1024) {
    file.value = undefined
    error.value = '附件不能为空，最大支持10 MB。'
    return
  }
  error.value = ''
  file.value = picked
}
async function submit() {
  if (!props.changes.canAdd || saving.value || !category.value || !amount.value || !reason.value.trim()) return
  const body = new FormData()
  body.set('expectedRowVersion', String(props.changes.rowVersion))
  body.set('category', category.value)
  body.set('amount', String(amount.value))
  body.set('reason', reason.value.trim())
  if (reversed.value) body.set('reversesId', reversed.value.id)
  if (file.value) body.set('file', file.value)
  saving.value = true
  error.value = ''
  try {
    const result = await submitBudgetAddition(props.applicationId, body, props.token)
    emit('updated', result)
    editing.value = false
    ElMessage.success(reversed.value ? '预算已冲销，待计划管理调整。' : '预算已追加，待计划管理调整。')
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : '请刷新并核对追加记录后重试。'
  } finally { saving.value = false }
}
</script>
<template>
  <section class="application-budget-changes" aria-label="立项预算">
    <header>
      <h3>立项预算</h3>
      <span v-if="changes.entries.some(e => !e.handledAt)">待计划管理调整</span>
      <button type="button" class="pdm-secondary-action" @click="showHistory()">追加记录</button>
      <button v-if="changes.canAdd" type="button" class="pdm-primary-action" data-pdm-primary @click="edit()"><Plus :size="14" />追加预算</button>
    </header>
    <div class="changes-scroll">
      <table>
        <thead><tr><th>费用分类</th><th>原立项预算</th><th>累计追加</th><th>最新立项预算</th></tr></thead>
        <tbody v-for="group in groups" :key="group.title">
          <tr class="subtotal">
            <th>{{ group.title }}</th><th>{{ budgetMoney(applicationBudgetTotal(comparison.original, group.labor)) }}</th>
            <th class="delta">{{ budgetDelta(applicationBudgetTotal(comparison.added, group.labor)) }}</th>
            <th>{{ budgetMoney(applicationBudgetTotal(comparison.latest, group.labor)) }}</th>
          </tr>
          <tr v-for="item in group.items" :key="item.key">
            <td>{{ item.name }}</td><td>{{ budgetMoney(comparison.original[item.key]) }}</td>
            <td><button v-if="item.key in comparison.added" class="delta" type="button" :aria-label="item.name + '追加记录'" @click="showHistory(item.key)">{{ budgetDelta(comparison.added[item.key]) }}<small v-if="!comparison.added[item.key]"> 已冲销</small></button><template v-else>—</template></td>
            <td>{{ budgetMoney(comparison.latest[item.key]) }}</td>
          </tr>
        </tbody>
        <tfoot><tr><th>合计</th><th>{{ budgetMoney(applicationBudgetTotal(comparison.original)) }}</th>
          <th class="delta">{{ budgetDelta(applicationBudgetTotal(comparison.added)) }}</th><th>{{ budgetMoney(latest) }}</th></tr></tfoot>
      </table>
    </div>
    <BudgetAdditionHistory v-if="history" :token="token" :source="{ applicationId }" :entries="changes.entries"
      :category="historyCategory" :can-reverse="changes.canAdd" @close="history = false" @reverse="edit" />
    <el-dialog v-model="editing" :title="reversed ? '冲销追加预算' : '追加立项预算'" width="min(480px, 94vw)" append-to-body
      :show-close="!saving" :close-on-click-modal="false" :close-on-press-escape="!saving" destroy-on-close>
      <div class="addition-form">
        <label>费用分类
          <el-select v-model="category" aria-label="费用分类" placeholder="选择费用分类" :disabled="!!reversed || saving">
            <el-option v-for="item in budgetCategories" :key="item.key" :value="item.key" :label="item.name" />
          </el-select>
        </label>
        <label>{{ reversed ? '冲销' : '追加' }}金额（元）
          <el-input-number v-model="amount" aria-label="变动金额" :disabled="!!reversed || saving" :controls="false" :min="0" :max="1000000000" :precision="2" />
        </label>
        <label>原因<el-input v-model="reason" :disabled="saving" :rows="3" type="textarea" maxlength="500" show-word-limit placeholder="请填写本次变动原因" /></label>
        <div class="attachment">
          <input ref="picker" type="file" hidden @change="chooseFile" />
          <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="saving" @click="($refs.picker as HTMLInputElement).click()"><Upload :size="14" />选择文件</button>
          <span>{{ file?.name ?? '选填，单个附件不超过 10 MB' }}</span>
          <button v-if="file" type="button" class="pdm-danger-action" :disabled="saving" @click="file = undefined">移除</button>
        </div>
        <strong>立项预算合计　{{ budgetMoney(latest) }} → {{ budgetMoney(budgetDifference(latest, -delta)) }}</strong>
        <span>确认后立即生效，执行预算由计划管理另行调整。</span>
        <span v-if="error" class="error" role="alert">{{ error }}</span>
      </div>
      <template #footer>
        <button type="button" class="pdm-secondary-action" :disabled="saving" @click="editing = false">取消</button>
        <button type="button" :class="reversed ? 'pdm-danger-action' : 'pdm-primary-action'" :disabled="saving || !category || !amount || !reason.trim()" @click="submit">
          {{ saving ? '提交中…' : reversed ? '确认冲销' : '确认追加' }}
        </button>
      </template>
    </el-dialog>
  </section>
</template>
<style scoped>
.application-budget-changes { min-width:0; font-size:var(--pdm-font-size-body) }
header,.attachment { display:flex; flex-wrap:wrap; align-items:center; gap:8px; margin:8px 0 }
header h3 { margin:0 auto 0 0; font-size:var(--pdm-font-size-heading) }
header span { color:var(--pdm-orange); font-size:var(--pdm-font-size-caption) }
.changes-scroll { overflow:auto }
table { border-collapse:collapse; width:100%; min-width:500px; font-variant-numeric:tabular-nums }
td,th { height:30px; text-align:center; padding:2px 6px; white-space:nowrap; border-bottom:1px solid var(--pdm-border-soft) }
thead,.subtotal { background:var(--pdm-table-header) }
tfoot { background:var(--pdm-theme-accent-soft) }
.delta { color:var(--pdm-green); font-weight:600 }
button.delta { padding:0; border:0; background:none; cursor:pointer; height:24px }
button.delta:hover { text-decoration:underline }
.addition-form { display:grid; gap:12px; font-size:var(--pdm-font-size-body) }
.addition-form label { display:grid; gap:6px }
.addition-form :deep(.el-input-number) { width:100% }
.attachment span { flex:1; min-width:90px; overflow-wrap:anywhere; color:var(--pdm-muted) }
.error { color:var(--pdm-danger) }
</style>
