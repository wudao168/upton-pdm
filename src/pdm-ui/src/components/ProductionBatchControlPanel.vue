<script setup lang="ts">
import { computed, ref, shallowRef, watch } from 'vue'
import { PdmApiError, recordProductionBatchControls } from '../api'
import { productionMovementLabels, productionRequestId } from '../productionTracking'
import type { ProductionBatchControlInput, ProductionBatchControlKind, ProductionLine, ProductionLot, ProductionReleaseRecord, ProductionScanContext } from '../productionTracking'
import { vQuantity } from '../quantityInput'
import { isFractionalCount, requiresWholeQuantity, u9UnitName } from '../u9Units'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{
  open: boolean
  record: ProductionReleaseRecord
  lineIds: readonly string[]
  token: string
  initialKind: ProductionBatchControlKind
  context: ProductionScanContext
}>()
const emit = defineEmits<{ close: []; updated: [record: ProductionReleaseRecord]; refresh: [] }>()

interface ControlRow {
  key: string
  line: ProductionLine
  lot: ProductionLot
  pausedQuantity: number
  sourceKind: string | null
  stage: string
  available: number
  quantity: number | ''
  checked: boolean
}

const scope = shallowRef<{ releaseId: string; packageNumber: string; rowVersion: number; token: string; kind: ProductionBatchControlKind }>()
const rows = ref<ControlRow[]>([])
const unavailableCount = ref(0)
const reason = ref('')
const pending = ref(false)
const error = ref('')
const refreshRequired = ref(false)
const attempt = shallowRef<ProductionBatchControlInput>()
const selected = computed(() => rows.value.filter(row => row.checked))
const selectedLotCount = computed(() => new Set(selected.value.map(row => row.lot.id)).size)
const title = computed(() => `批量${productionMovementLabels[scope.value?.kind ?? props.initialKind]}`)
const destructive = computed(() => scope.value?.kind === 'Cancelled' || scope.value?.kind === 'TaskCancelled')
const effect = computed(() => {
  if (scope.value?.kind === 'Cancelled') return '本次处理会扣减所选数量的业务需求。'
  if (scope.value?.kind === 'TaskCancelled') return '所选数量的加工任务会取消，业务需求继续等待重新分配。'
  return scope.value?.kind === 'Resume' ? '所选数量将恢复流转。' : '所选数量将暂停流转。'
})
const scopeChanged = computed(() => !!scope.value && (scope.value.releaseId !== props.record.state.releasePackageId || scope.value.token !== props.token))
const stale = computed(() => refreshRequired.value || scopeChanged.value ||
  !attempt.value && scope.value?.rowVersion !== props.record.rowVersion)

function initialize() {
  const { record, initialKind: kind, token } = props
  scope.value = { releaseId: record.state.releasePackageId, packageNumber: record.state.packageNumber, rowVersion: record.rowVersion, token, kind }
  pending.value = false
  error.value = ''
  refreshRequired.value = false
  attempt.value = undefined
  reason.value = ''
  const lineIds = new Set(props.lineIds)
  const lines = new Map(record.state.lines.filter(line => lineIds.has(line.id)).map(line => [line.id, line]))
  const lots = new Map(record.state.lots.filter(lot => lines.has(lot.lineId)).map(lot => [lot.id, lot]))
  const rowByKey = new Map<string, ControlRow>()
  for (const action of props.context.actions) {
    if (action.post !== 'Control' || action.kind !== kind || !(action.remainingQuantity > 0)) continue
    const lot = lots.get(action.lotId)
    if (!lot) continue
    const line = lines.get(lot.lineId)!
    const sourceKind = action.sourceKind ?? null
    const key = `${lot.id}:${sourceKind ?? ''}`
    if (!rowByKey.has(key)) rowByKey.set(key, {
      key, line, lot, sourceKind, pausedQuantity: action.pausedQuantity ?? 0, stage: action.sourceName || (sourceKind === null ? '历史整批暂停' : '当前环节'),
      available: action.remainingQuantity, quantity: action.remainingQuantity, checked: false,
    })
  }
  const counts = new Map<string, number>()
  for (const row of rowByKey.values()) counts.set(row.line.id, (counts.get(row.line.id) ?? 0) + 1)
  unavailableCount.value = lines.size - counts.size
  rows.value = [...rowByKey.values()]
  for (const row of rows.value) row.checked = counts.get(row.line.id) === 1
}

watch(() => props.open, open => { if (open) initialize() }, { immediate: true })

function close() {
  if (!pending.value) emit('close')
}

function handleDialogUpdate(open: boolean) {
  if (!open) close()
}

async function submit() {
  const target = scope.value
  if (!target || pending.value || stale.value) return
  if (!attempt.value) {
    if (!selected.value.length) return
    if (!reason.value.trim()) { error.value = '请填写处理原因及实物去向。'; return }
    const items: ProductionBatchControlInput['items'] = []
    for (const row of selected.value) {
      if (typeof row.quantity !== 'number' || !Number.isFinite(row.quantity) || row.quantity <= 0 || row.quantity > row.available) {
        error.value = '处理数量须大于零，且不能超过该环节的可处理数量。'
        return
      }
      if (isFractionalCount(row.quantity, row.line.unit)) {
        error.value = `${row.line.drawingNumber || row.line.name} 的处理数量必须填写整数。`
        return
      }
      if (target.kind === 'Resume' && row.sourceKind === null && row.quantity !== row.available) {
        error.value = '历史整批暂停需一次恢复该批次的全部可恢复数量。'
        return
      }
      items.push({ lotId: row.lot.id, sourceKind: row.sourceKind, quantity: row.quantity })
    }
    attempt.value = { kind: target.kind, items, reason: reason.value.trim(), requestId: productionRequestId(), expectedRowVersion: target.rowVersion }
  }
  pending.value = true
  error.value = ''
  try {
    const record = await recordProductionBatchControls(target.releaseId, attempt.value, target.token)
    if (scope.value !== target || !props.open || scopeChanged.value) return
    attempt.value = undefined
    emit('updated', record)
    emit('close')
  } catch (cause) {
    if (scope.value !== target || !props.open || scopeChanged.value) return
    if (cause instanceof PdmApiError && cause.status >= 400 && cause.status < 500 && cause.status !== 408 && cause.status !== 429) {
      attempt.value = undefined
      if (cause.status === 409 || cause.status === 403) refreshRequired.value = true
    }
    error.value = userErrorMessage(cause instanceof Error ? cause.message : '')
  } finally {
    if (scope.value === target) pending.value = false
  }
}
</script>

<template>
  <el-dialog :model-value="open" :title="title" width="min(820px, calc(100vw - 24px))" append-to-body
    :close-on-click-modal="false" :close-on-press-escape="!pending" :show-close="!pending" @update:model-value="handleDialogUpdate">
    <div class="production-batch-control">
      <p class="production-batch-control__summary"><strong>{{ scope?.packageNumber }}</strong> · {{ effect }}</p>
      <p v-if="unavailableCount" class="production-batch-control__detail">所选物料中有 {{ unavailableCount }} 项在本操作下没有可办理的批次环节。</p>
      <p v-if="stale" role="status">批次状态或操作权限需要重新核对，请刷新后重试。</p>
      <p v-if="error" role="alert" class="production-batch-control__error">{{ error }}</p>
      <p v-if="attempt && !pending" role="status">提交结果待核实。重试会沿用原操作编号和内容。</p>
      <p v-if="!rows.length" role="status">当前没有可批量处理的环节。请核对批次状态和流程管理权限。</p>
      <template v-else>
        <div class="production-batch-control__table pdm-table-scroll">
          <table class="pdm-edit-table" aria-label="本次可处理的生产环节">
            <thead><tr><th scope="col">选择</th><th scope="col">物料</th><th scope="col">批次</th><th scope="col">发生环节</th><th scope="col">可处理数量</th><th scope="col">处理数量</th></tr></thead>
            <tbody>
              <tr v-for="row in rows" :key="row.key">
                <td><input v-model="row.checked" type="checkbox" :disabled="pending || !!attempt || stale"
                  :aria-label="`选择 ${row.line.drawingNumber || row.line.name} ${row.lot.id.slice(0, 8)} ${row.stage}`"></td>
                <td>{{ row.line.drawingNumber || row.line.name }}<small v-if="row.line.drawingNumber && row.line.name">{{ row.line.name }}</small></td>
                <td :title="row.lot.id">{{ row.lot.route === 'Self' ? '自制' : '外协' }} · {{ row.lot.id.slice(0, 8) }}</td>
                <td>{{ row.stage }}<small v-if="destructive && row.pausedQuantity > 0">优先扣减已暂停的 {{ row.pausedQuantity }} {{ u9UnitName(row.line.unit) }}</small></td>
                <td>{{ row.available }} {{ u9UnitName(row.line.unit) }}</td>
                <td><input v-quantity="requiresWholeQuantity(row.line.unit)" v-model.number="row.quantity" class="pdm-table-input" type="number" step="any" :max="row.available"
                  :disabled="!row.checked || pending || !!attempt || stale" :readonly="scope?.kind === 'Resume' && row.sourceKind === null"
                  :aria-label="`处理数量 ${row.line.drawingNumber || row.line.name} ${row.lot.id.slice(0, 8)} ${row.stage}`"></td>
              </tr>
            </tbody>
          </table>
        </div>
        <p class="production-batch-control__detail" aria-live="polite">已选 {{ selectedLotCount }} 个批次，{{ selected.length }} 个环节。</p>
        <label class="production-batch-control__reason">处理原因及实物去向
          <textarea v-model="reason" rows="3" :disabled="pending || !!attempt || stale"></textarea>
        </label>
      </template>
    </div>
    <template #footer>
      <button type="button" class="pdm-secondary-action" :disabled="pending" @click="close">关闭</button>
      <button v-if="stale" type="button" class="pdm-secondary-action" :disabled="pending" @click="emit('refresh')">刷新批次</button>
      <button v-else type="button" :class="destructive ? 'pdm-danger-action' : 'pdm-primary-action'"
        :data-pdm-primary="destructive ? undefined : ''" :disabled="pending || !selected.length" @click="submit">
        {{ pending ? '正在确认…' : attempt ? '重试确认' : '确认处理' }}
      </button>
    </template>
  </el-dialog>
</template>

<style scoped>
.production-batch-control { display: grid; gap: 10px; min-width: 0; }
.production-batch-control p { margin: 0; }
.production-batch-control__detail { color: var(--pdm-muted); }
.production-batch-control__error { color: var(--pdm-danger); }
.production-batch-control__table { max-height: 46vh; overflow: auto; }
.production-batch-control__table table { min-width: 540px; }
.production-batch-control__table :is(th, td) { text-align: center; vertical-align: middle; }
.production-batch-control__table td small { display: block; color: var(--pdm-muted); }
.production-batch-control__table input[type="number"] { width: 92px; text-align: center; }
.production-batch-control__reason { display: grid; gap: 4px; }
.production-batch-control__reason textarea {
  width: 100%; box-sizing: border-box; padding: 5px 8px; resize: vertical;
  color: inherit; font: inherit; background: var(--pdm-surface);
  border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 8px;
}
</style>
