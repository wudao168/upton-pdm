<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { controlProductionPackage, previewProductionPackage } from '../api'
import { packageFlowLabel, packageActionLabel, productionRequestId, type ProductionPackageAction, type ProductionPackagePreview,
  type ProductionPackageControl, type ProductionReleaseSummary, type ProductionReleaseRecord } from '../productionTracking'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{ token: string; action: ProductionPackageAction; packages: ProductionReleaseSummary[] }>()
const emit = defineEmits<{ close: [refresh: boolean]; updated: [record: ProductionReleaseRecord] }>()
const effects: Record<ProductionPackageAction, string> = {
  Pause: '暂停整包线上办理，保留现有进度。以后可恢复，也可以直接转线下或取消剩余需求。',
  Resume: '恢复整包线上办理。单独暂停的批次或环节仍需单独恢复。',
  Offline: '结束线上制造跟踪，保留需求和历史。后续在线下执行，不会自动记为已齐套。可恢复跟踪。',
  Reopen: '恢复到转线下前的状态。转线下前已暂停的发布包仍为暂停，线下进度不自动补录。',
  Cancel: '永久取消整包剩余生产需求。保留已领用数量和历史记录。此操作不可撤销。',
}
interface Row {
  id: string
  number: string
  preview?: ProductionPackagePreview
  input?: ProductionPackageControl
  error?: string
  done?: boolean
}
const rows = ref<Row[]>(props.packages.map(item => ({ id: item.releasePackageId, number: item.packageNumber })))
const reason = ref(''), disposition = ref(''), loading = ref(true), saving = ref(false), submitted = ref(false)
const needsDisposition = computed(() => rows.value.some(item => item.preview?.requiresDisposition))
const blocked = computed(() => rows.value.some(item => !item.preview || item.preview.blockers.length))
const completed = computed(() => rows.value.filter(item => item.done).length)
const ready = computed(() => !loading.value && !saving.value && !blocked.value && rows.value.length > completed.value
  && reason.value.trim() && (!needsDisposition.value || disposition.value.trim()))
const controller = new AbortController()
onBeforeUnmount(() => controller.abort())
onMounted(async () => {
  const queue = rows.value.slice()
  async function inspect() {
    while (!controller.signal.aborted) {
      const row = queue.shift()
      if (!row) return
      try {
        const result = await previewProductionPackage(row.id, props.action, props.token, controller.signal)
        if (row.id !== result.releasePackageId || props.action !== result.action || !Number.isInteger(result.rowVersion) || result.rowVersion <= 0 || !Array.isArray(result.blockers))
          throw new Error('发布包预览与所选操作不符，请关闭并刷新列表。')
        row.preview = result
      } catch (cause) {
        row.error = userErrorMessage(cause instanceof Error ? cause.message : '读取影响范围失败，请重新预览。')
      }
    }
  }
  await Promise.all(Array.from({ length: Math.min(queue.length, 4) }, inspect))
  loading.value = false
})
function close() {
  if (!saving.value) emit('close', submitted.value || blocked.value && !loading.value)
}
async function confirm() {
  if (!ready.value) return
  saving.value = true
  submitted.value = true
  try {
    for (const row of rows.value) {
      if (controller.signal.aborted) return
      if (!row.preview || row.done) continue
      row.error = ''
      row.input ??= { action: props.action, expectedRowVersion: row.preview.rowVersion, requestId: productionRequestId(),
        reason: reason.value.trim(), disposition: row.preview.requiresDisposition ? disposition.value.trim() : undefined }
      try {
        const result = await controlProductionPackage(row.id, row.input, props.token)
        if (result.state.releasePackageId !== row.id) throw new Error('回执与发布包不一致，请关闭并刷新核对。')
        row.done = true
        if (!controller.signal.aborted) emit('updated', result)
      } catch (cause) {
        row.error = userErrorMessage(cause instanceof Error ? cause.message : '提交结果待核实。')
      }
    }
  } finally { saving.value = false }
  if (completed.value === rows.value.length && !controller.signal.aborted) close()
}
</script>

<template>
  <el-dialog :model-value="true" :title="packageActionLabel[action] + ' · ' + rows.length + ' 个发布包'" append-to-body
    width="min(820px, calc(100vw - 24px))" :show-close="!saving" :close-on-click-modal="false" :close-on-press-escape="!saving"
    @update:model-value="close">
    <section class="package-control">
      <strong>{{ effects[action] }}</strong>
      <p>按整包处理，包含所有分页和筛选外的明细。原发布包、图纸和 BOM 保留。</p>
      <p v-if="action === 'Reopen' && rows.some(row => row.preview?.targetStatus === 'Paused')" role="status">该包恢复跟踪后仍为整包暂停，需再执行整包恢复才能继续生产。</p>
      <p v-if="action === 'Offline' && packages.some(item => item.flowStatus === 'Paused')">整包暂停后转为线下的发布包，恢复跟踪时仍为整包暂停。</p>
      <p v-if="rows.length > 1">按包分别提交。个别失败时，其他已成功的发布包保留结果。</p>
      <div class="pdm-table-scroll">
        <table aria-label="整包操作影响范围">
          <thead><tr><th>发布包</th><th>物料项</th><th>批次</th><th>剩余数量</th><th>已领数量</th><th>办理后状态</th><th>核对结果</th></tr></thead>
          <tbody><tr v-for="row in rows" :key="row.id">
            <td>{{ row.number }}</td><td>{{ row.preview?.lineCount ?? '—' }}</td><td>{{ row.preview?.lotCount ?? '—' }}</td>
            <td>{{ row.preview?.remainingQuantity ?? '—' }}</td><td>{{ row.preview?.issuedQuantity ?? '—' }}</td>
            <td>{{ row.preview ? packageFlowLabel(row.preview.targetStatus) || '跟踪中' : '—' }}</td>
            <td><span v-if="row.error || row.preview?.blockers.length" role="alert">{{ row.error || row.preview?.blockers.join('，') }}</span>
              <span v-else>{{ row.done ? '已完成' : !row.preview ? '核对中…' : row.preview.requiresDisposition ? '需填写实物处置' : '可办理' }}</span></td>
          </tr></tbody>
        </table>
      </div>
      <p v-if="loading" role="status">正在核对影响范围…</p>
      <p v-else-if="blocked" role="alert">有发布包未通过核对，本次不会提交。请关闭后重新选择。</p>
      <template v-else>
        <label>操作原因（必填）<textarea v-model="reason" rows="2" required :disabled="submitted" placeholder="请说明本次整包操作的原因"></textarea></label>
        <label v-if="needsDisposition">实物处置说明（必填）<textarea v-model="disposition" rows="2" required :disabled="submitted" placeholder="填写已加工、外协或库存实物的去向及处理方式"></textarea></label>
      </template>
      <p v-if="submitted" role="status">已完成 {{ completed }} / {{ rows.length }} 个发布包。<template v-if="!saving">请核对未成功项。重试沿用原操作编号，跳过已完成项。状态已变更时请关闭并重新预览。</template></p>
    </section>
    <template #footer>
      <button type="button" class="pdm-secondary-action" :disabled="saving" @click="close">关闭</button>
      <button type="button" :class="action === 'Cancel' ? 'pdm-danger-action' : 'pdm-primary-action'" :disabled="!ready" @click="confirm">
        {{ saving ? '提交中…' : submitted ? '重试未完成' : action === 'Cancel' ? '确认取消' : '确认提交' }}
      </button>
    </template>
  </el-dialog>
</template>

<style scoped>
.package-control{display:grid;gap:10px;font-size:var(--pdm-font-size-body);color:var(--pdm-text);line-height:1.6}
.package-control p{margin:0}
.package-control .pdm-table-scroll{max-height:34vh;overflow:auto}
.package-control table{width:100%;min-width:560px;border-collapse:collapse}
.package-control :is(th,td){padding:6px;text-align:center;vertical-align:middle;border-bottom:1px solid var(--pdm-border)}
.package-control th{position:sticky;top:0;background:var(--pdm-surface);white-space:nowrap}
.package-control td:last-child{max-width:250px;white-space:normal;overflow-wrap:anywhere}
.package-control label{display:grid;gap:4px}
.package-control textarea{resize:vertical;font:inherit;padding:6px 10px;background:var(--pdm-surface);border:1px solid var(--pdm-container-border,var(--pdm-border));color:inherit;border-radius:8px}
.package-control [role=alert]{color:var(--pdm-danger)}
</style>
