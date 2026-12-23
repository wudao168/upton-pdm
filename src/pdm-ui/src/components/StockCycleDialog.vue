<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from 'vue'
import { ElMessageBox } from 'element-plus'
import { maintainStockedMaterial } from '../api'
import { userErrorMessage } from '../userErrorMessage'
import type { StockCycleSummary, StockedMaterialRow } from '../stockedMaterials'
import { adjustmentError, cycleAdvice, cycleInsufficientReason, cycleLabels, daysLabel, makeAdjustment, maxStock, recommendations, trend, unitLabel, type Adjustment } from '../stockCycle'
import QuantityInputNumber from './QuantityInputNumber.vue'

const props = defineProps<{ token: string; summary: StockCycleSummary; canManage: boolean }>()
const emit = defineEmits<{ changed: [] }>()
const history = ref<StockedMaterialRow>()
const detail = computed(() => history.value?.cycle)
const purchases = computed(() => detail.value ? trend(detail.value) : [])
const rows = ref<Adjustment[]>([])
const busy = ref(false)
const preview = ref(false)
const finished = ref(false)
const selected = computed(() => rows.value.filter(a => a.selected))
const valid = computed(() => selected.value.length > 0 && !selected.value.some(adjustmentError))
const visible = computed(() => preview.value ? selected.value : rows.value)
const settings = computed(() => props.summary.settings)
const advice = (a: Adjustment) => recommendations(a, settings.value.targetMonths)
function optimize(items: StockedMaterialRow[]) {
  if (!props.canManage || busy.value) return
  history.value = undefined
  rows.value = items.filter(r => r.cycle && r.snapshot.plan).map(makeAdjustment)
  preview.value = false
  finished.value = false
}
const applicable = computed(() => selected.value.filter(a => {
  const c = a.row.cycle!
  const plan = a.row.snapshot.plan!
  const delta = (advice(a)?.reorder ?? 0) - (plan.reorderQuantity ?? 0)
  return !a.state && !a.row.snapshot.lastError && !c.idle && advice(a)?.reorder != null && plan.isEffective && !!plan.syncedAt
    && a.reorder === plan.reorderQuantity && a.safety === plan.safetyStockQuantity
    && (['frequent', 'veryFrequent'].includes(c.rating) ? delta > 0 : ['long', 'veryLong'].includes(c.rating) && delta < 0)
}))
function useAdvice(a: Adjustment) {
  const suggestion = advice(a)
  if (suggestion?.reorder != null) a.reorder = suggestion.reorder
  if (suggestion?.safety != null) a.safety = suggestion.safety
  a.selected = !adjustmentError(a)
}
let session = 0
function reset() {
  session++
  rows.value = []
  history.value = undefined
}
onBeforeUnmount(reset)
defineExpose({ show: (row: StockedMaterialRow) => { history.value = row }, optimize, reset })
async function submit() {
  if (busy.value || !valid.value || !preview.value || !props.canManage || finished.value) return
  const id = session, token = props.token, updates = selected.value.slice()
  busy.value = true
  try {
    try {
      await ElMessageBox.confirm('将逐项更新 ' + updates.length + ' 个料号的 U9C 库存规划及关联规划设置，并回查结果。失败时停止，已成功的项保留。', '确认同步库存参数', { confirmButtonText: '确认同步', cancelButtonText: '取消', type: 'warning' })
    } catch { return }
    for (const item of updates) {
      if (session !== id || token !== props.token || !props.canManage) break
      item.state = 'saving'
      try {
        await maintainStockedMaterial(item.row.material.id, { safetyStockQuantity: item.safety,
          reorderQuantity: item.reorder!, expectedSyncedAt: item.row.snapshot.plan!.syncedAt }, token)
        item.state = 'saved'
      } catch (error) {
        item.state = 'failed'
        item.message = userErrorMessage(error instanceof Error ? error.message : '同步未完成，请回读后核对。')
        break
      }
    }
    if (id === session) {
      finished.value = true
      emit('changed')
    }
  } finally { busy.value = false }
}
</script>

<template>
  <el-dialog :model-value="!!history" title="采购周期分析" width="min(800px, 96vw)" append-to-body @close="history = undefined">
    <section v-if="history && detail" class="cycle-body">
      <strong>{{ history.material.materialCode }} · {{ history.material.name }}（{{ unitLabel(history) }}）</strong>
      <p>{{ cycleLabels[detail.rating] }} · {{ cycleAdvice(history) }}　近 {{ detail.sampleMonths }} 个月 {{ detail.sampleCount }} 次，平均间隔 {{ daysLabel(detail.averageDays) }}，目标 {{ settings.minDays }}～{{ settings.maxDays }} 天</p>
      <p>上次采购 {{ detail.history[0]?.date ?? '—' }}　距今 {{ daysLabel(detail.daysSince) }}　上次间隔 {{ daysLabel(detail.lastInterval) }}　近一年 {{ detail.annualCount ?? '—' }} 次</p>
      <p v-if="detail.rating === 'insufficient' && (summary.insufficientReason || detail.insufficientReason)">{{ cycleInsufficientReason(detail, summary) }}</p>
      <template v-else>
        <p v-if="summary.notice">{{ summary.notice }}</p>
        <p v-if="detail.differentUnitLines">另有 {{ detail.differentUnitLines }} 行采购单位不一致，未合计，请核对单位。</p>
      </template>
      <p v-if="detail.idle">已达到 {{ settings.idleDays }} 天未采购提醒，请先核对是否仍需常备。</p>
      <p v-if="detail.monthlyEstimate != null">近 {{ settings.usageMonths }} 个月月均采购 {{ +detail.monthlyEstimate.toFixed(4) }} × {{ settings.targetMonths }} 个月，参考再订货量 {{ detail.suggestedQuantity }}。采购量仅作估算，未扣除库存变化。</p>
      <p v-else>历史或有效用量样本不足时不自动推算再订货量。实际用量和交期可在库存参数优化中核算。</p>
      <strong>采购数量趋势与明细　{{ summary.from ?? '—' }} 至 {{ summary.through ?? '—' }}</strong>
      <el-table data-pdm-column-layout="scroll" :data="purchases" max-height="320" empty-text="统计期内暂无同单位采购记录">
        <el-table-column label="采购日期" prop="date" width="110" />
        <el-table-column label="订单数" prop="orders" width="68" />
        <el-table-column label="数量" prop="quantity" width="95" />
        <el-table-column label="采购量对比" min-width="115"><template #default="{ row }"><div class="cycle-bar"><i :style="{width: row.percent + '%'}" /></div></template></el-table-column>
        <el-table-column label="间隔" width="78"><template #default="{ row }">{{ daysLabel(row.gap) }}</template></el-table-column>
        <el-table-column label="估算扣除量" width="98" prop="excludedQuantity" />
      </el-table>
      <p>同日订单合并为一次。仅一天采购且超过典型单次采购量中位数两倍的项目用量仅从估算中扣除。采购日期和次数保留原始记录。</p>
      <div class="cycle-actions"><el-button v-if="canManage" data-pdm-primary type="primary" @click="optimize([history])">库存参数优化</el-button></div>
    </section>
  </el-dialog>
  <el-dialog :model-value="rows.length > 0" :title="finished ? '库存参数同步结果' : preview ? '库存参数变更预览' : '库存参数优化'"
    width="min(1150px, 96vw)" :close-on-click-modal="false" :close-on-press-escape="!busy" :show-close="!busy" append-to-body @close="reset">
    <section class="cycle-body">
      <template v-if="!preview">
        <p v-if="summary.notice">{{ summary.notice }} 数据截至 {{ summary.through ?? '—' }}。</p>
        <p>共 {{ rows.length }} 项，勾选本次调整的料号。展开「核算」可补录实际用量、交期和包装约束，核算条件仅本次使用。未填实际月用量时按历史采购量估算。</p>
        <p>再订货量按 {{ settings.targetMonths }} 个月用量和最小采购量取较大值，再向上取整包。安全库存按月用量 ÷ 30 ×（交期天数 ＋ 波动缓冲天数）参考，若已另计交期需求，请勿重复计入。</p>
      </template>
      <p v-else-if="!finished">请核对变更前后的数量。确认后将同步至 U9C，安全库存量须大于零。</p>
      <p v-else role="status">已回查一致 {{ selected.filter(a => a.state === 'saved').length }} 项，失败 {{ selected.filter(a => a.state === 'failed').length }} 项，未执行 {{ selected.filter(a => !a.state).length }} 项。{{ selected.find(a => a.message)?.message }}</p>
      <div class="cycle-scroll">
        <table class="cycle-table" data-pdm-column-layout="custom" data-pdm-min-width="900">
          <thead><tr><th v-if="!preview">选择</th><th>料号 / 名称</th><th>单位</th><th>调整依据</th><th>再订货量 · 原 → 新</th><th>安全库存 · 原 → 新</th><th>状态</th></tr></thead>
          <tbody v-for="a in visible" :key="a.row.material.id">
            <tr>
              <td v-if="!preview"><input v-model="a.selected" type="checkbox" :aria-label="'调整 ' + a.row.material.materialCode" /></td>
              <td>{{ a.row.material.materialCode }}<br>{{ a.row.material.name }}</td>
              <td>{{ unitLabel(a.row) }}</td>
              <td>{{ cycleAdvice(a.row) }}<br>{{ a.actual != null ? '实际月用量 ' + a.actual : a.row.cycle?.monthlyEstimate != null ? '月均采购估算 ' + (+a.row.cycle.monthlyEstimate.toFixed(4)) : '人工核对' }}</td>
              <td>{{ a.row.snapshot.plan?.reorderQuantity ?? '—' }} → <b v-if="preview">{{ a.reorder }}</b><QuantityInputNumber v-else v-model="a.reorder" aria-label="新再订货量" :min="0" :max="maxStock" controls-position="right" /></td>
              <td>{{ a.row.snapshot.plan?.safetyStockQuantity }} → <b v-if="preview">{{ a.safety }}</b><QuantityInputNumber v-else v-model="a.safety" aria-label="新安全库存量" :min="0" :max="maxStock" controls-position="right" /></td>
              <td>{{ a.state === 'saved' ? '回查一致' : a.state === 'saving' ? '同步中' : a.state === 'failed' ? '请回读核对' : finished ? '未执行' : adjustmentError(a) || '待确认' }}</td>
            </tr>
            <tr v-if="!preview"><td colspan="7">
              <details>
                <summary>核算 · 再订货量 {{ advice(a)?.reorder ?? '—' }}　安全库存 {{ advice(a)?.safety ?? '—' }}</summary>
                <div class="cycle-inputs">
                  <label>实际月用量<QuantityInputNumber v-model="a.actual" :min="0" :max="maxStock" controls-position="right" /></label>
                  <label>最小采购量<QuantityInputNumber v-model="a.minimum" :min="0" :max="maxStock" controls-position="right" /></label>
                  <label>每包数量<QuantityInputNumber v-model="a.pack" :min="0" :max="maxStock" controls-position="right" /></label>
                  <label>平均交期（天）<el-input-number v-model="a.lead" :min="1" :max="3650" :precision="0" controls-position="right" /></label>
                  <label>波动缓冲（天）<el-input-number v-model="a.buffer" :min="0" :max="3650" :precision="0" controls-position="right" /></label>
                  <el-button :disabled="!advice(a)" @click="useAdvice(a)">采用建议</el-button>
                </div>
                <span v-if="!advice(a)">请核对单位、用量和包装。采购不足 3 次或数据不完整时仅支持人工调整。</span>
              </details>
            </td></tr>
          </tbody>
        </table>
      </div>
      <div class="cycle-actions">
        <span>已选 {{ selected.length }} 项</span>
        <el-button v-if="!preview" :disabled="!applicable.length" title="只填入已勾选、尚未调整、方向与周期一致的建议，仍需预览和确认" @click="applicable.forEach(useAdvice)">采用勾选建议（{{ applicable.length }}）</el-button>
        <el-button :disabled="busy" @click="reset">{{ finished ? '关闭' : '取消' }}</el-button>
        <el-button v-if="preview && !finished" :disabled="busy" @click="preview = false">返回修改</el-button>
        <el-button v-if="!finished" data-pdm-primary type="primary" :loading="busy" :disabled="!valid || !canManage" @click="preview ? submit() : preview = true">{{ preview ? '确认同步' : '预览变更' }}</el-button>
      </div>
    </section>
  </el-dialog>
</template>

<style scoped>
.cycle-body { display:grid; gap:10px; grid-template-columns:minmax(0,1fr); font-size:var(--pdm-font-size-body); color:var(--pdm-text); }
.cycle-body p { margin:0; line-height:1.6; }
.cycle-bar { height:7px; border-radius:999px; background:var(--pdm-bg); overflow:hidden; }
.cycle-bar i { display:block; height:100%; background:var(--pdm-theme-accent); border-radius:inherit; }
.cycle-actions,.cycle-inputs { display:flex; gap:8px; flex-wrap:wrap; align-items:center; justify-content:flex-end; }
.cycle-scroll { max-height:55vh; overflow:auto; }
.cycle-table { width:100%; min-width:900px; border-collapse:collapse; }
.cycle-table th,.cycle-table td { padding:6px; vertical-align:middle; text-align:center; }
.cycle-table th { position:sticky; top:0; background:var(--pdm-bg); z-index:2; }
.cycle-table tbody { border-bottom:1px solid var(--pdm-border); }
.cycle-table summary { cursor:pointer; color:var(--pdm-link); }
.cycle-inputs { justify-content:center; margin:10px 0; align-items:flex-end; }
.cycle-inputs label { display:grid; gap:4px; }
.cycle-table :deep(.el-input-number) { width:116px; }
</style>
