<script setup lang="ts">
import { releaseDecisionMessage } from '../releaseApprovalFeedback'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { decideElectricalApproval, downloadElectricalApprovalDrawing, PdmApiError, readElectricalApproval, requestJson } from '../api'
import { releaseUnitCode } from '../releaseEarlyCredits'
import { u9UnitName } from '../u9Units'
import { userErrorMessage } from '../userErrorMessage'
import type { ElectricalApprovalDetail, MyApprovalTask } from '../types'
import ReleaseReviewProgress from './ReleaseReviewProgress.vue'
import ReleaseApprovalProgress from './ReleaseApprovalProgress.vue'
import ElectricalDrawingReleaseLayout from './ElectricalDrawingReleaseLayout.vue'

const props = defineProps<{ task: MyApprovalTask; token: string; embedded?: boolean }>()
const emit = defineEmits<{ done: [message?: string]; invalid: []; back: []; saving: [value: boolean] }>()
const detail = ref<ElectricalApprovalDetail>()
const checked = ref<string[]>([])
type Sheet = { checklist?: string[]; title: string; step: string; version: number; note?: string; columns: string[]; rows: (string | null)[][] }
const sheet = ref<Sheet>()
const ready = computed(() => !!detail.value || !!sheet.value)
const checkRelease = computed(() => ready.value && (props.task.assignedKind === 'release' || props.task.electricalApproval))
const progress = ref<InstanceType<typeof ReleaseReviewProgress>>()
function recordPath() {
  const t = props.task
  const id = t.kind === 'validationPlan' ? t.validationPlanId : t.releasePackageId
  if (!t.assignedKind || !id) throw new Error('缺少审批单信息')
  return '/api/assigned-approvals/' + [t.assignedKind, id, t.id].map(encodeURIComponent).join('/')
}
const opinion = ref(''), error = ref('')
const loading = ref(false), saving = ref(false)
const scopeNames = { ElectricalLongLead: '长交期发布', ElectricalFormal: '正式发布', ElectricalSupplement: '增补发布', ElectricalDrawing: '电气图纸发布' }
const priorities: Record<string, string> = { Normal: '普通', Priority: '优先', Urgent: '紧急' }
const removals = computed(() => detail.value?.confirmedRemovedBomItemIds?.length ?? 0)
const items = computed(() => [
  ...(detail.value?.items ?? []).map(item => ({ item, removed: false })),
  ...(detail.value?.removedItems ?? []).map(item => ({ item, removed: true })),
])
const page = ref(1), pageSize = 50
const drawingFiles = computed(() => detail.value?.drawingFiles ?? [])
const drawingReview = computed(() => props.task.electricalDrawingApproval || detail.value?.scope === 'ElectricalDrawing')
const pages = computed(() => Math.max(1, Math.ceil((sheet.value?.rows.length ?? items.value.length) / pageSize)))
const rows = computed(() => items.value.slice((page.value - 1) * pageSize, page.value * pageSize))
let generation = 0

function invalid() {
  sheet.value = undefined
  detail.value = undefined
  opinion.value = ''
  emit('invalid')
}
function lostAccess(cause: unknown) {
  return cause instanceof PdmApiError && [401, 403, 404, 409, 410].includes(cause.status)
}
async function downloadDrawing(versionId: string, fileName: string) {
  try { await downloadElectricalApprovalDrawing(props.task.id, versionId, fileName, props.token) }
  catch { error.value = '无法读取本次审批的图纸，请刷新后重试。' }
}
async function load() {
  if (saving.value || loading.value) return
  if (!props.token || (!props.task.electricalApproval && !props.task.assignedKind) || props.task.canDecide === false) return invalid()
  const request = ++generation
  loading.value = true
  error.value = ''
  try {
    if (props.task.assignedKind) {
      const value = await requestJson<Sheet>(recordPath(), { cache: 'no-store' }, props.token)
      if (request !== generation) return
      if (!Array.isArray(value?.columns) || !Array.isArray(value?.rows)) return invalid()
      checked.value = []
      sheet.value = value
      page.value = Math.min(page.value, pages.value)
      return
    }
    const value = await readElectricalApproval(props.task.id, props.token)
    if (request !== generation) return
    if (props.task.electricalDrawingApproval && (value.scope !== 'ElectricalDrawing' || !Array.isArray(value.drawingFiles)
      || props.task.releasePackageNumber && value.packageNumber !== props.task.releasePackageNumber)) return invalid()
    if (value.taskId !== props.task.id || value.projectId !== props.task.projectId
      || !Object.hasOwn(scopeNames, value.scope) || !Array.isArray(value.items)) return invalid()
    detail.value = value
    page.value = Math.min(page.value, pages.value)
  } catch (cause) {
    if (request !== generation) return
    if (lostAccess(cause)) return invalid()
    detail.value = undefined
    sheet.value = undefined
    error.value = '审批清单读取失败，请检查网络后重新加载。'
  } finally { if (request === generation) loading.value = false }
}
async function decide(decision: 'Approved' | 'Rejected') {
  if (!ready.value || saving.value || loading.value) return
  if (decision === 'Approved' && checkRelease.value && !progress.value?.complete) return
  const comment = opinion.value.trim()
  if (decision === 'Approved' && sheet.value?.checklist?.some(x => !checked.value.includes(x))) {
    error.value = '请先完成本单的全部检查项。'
    return
  }
  if (!comment && (decision === 'Rejected' || detail.value?.requireOpinion)) {
    error.value = decision === 'Rejected' ? '退回前请填写原因。' : '此节点通过前必须填写审批意见。'
    return
  }
  const request = ++generation
  saving.value = true
  error.value = ''
  try {
    if (sheet.value) await requestJson<void>(recordPath() + '/decision', {
      method: 'POST', body: JSON.stringify({ version: sheet.value.version, approve: decision === 'Approved', comment, checklist: sheet.value.checklist ? checked.value : undefined }),
    }, props.token)
    else await decideElectricalApproval(props.task.id, decision, comment, props.token)
    if (request !== generation) return
    detail.value = undefined
    sheet.value = undefined
    opinion.value = ''
    emit('done', releaseDecisionMessage(props.task, decision))
  } catch (cause) {
    if (request !== generation) return
    if (lostAccess(cause)) return invalid()
    if (cause instanceof PdmApiError && [400, 422].includes(cause.status)) error.value = userErrorMessage(cause.message)
    else {
      detail.value = undefined
      sheet.value = undefined
      error.value = '审批结果尚未确认，请重新加载，确认仍需本人审批后再操作。'
    }
  } finally { if (request === generation) saving.value = false }
}
watch(saving, value => emit('saving', value), { flush: 'sync' })
watch(() => [props.task.id, props.task.projectId, props.task.releasePackageId, props.task.canDecide, props.token] as const, (value, previous) => {
  if (previous && previous.every((part, i) => part === value[i])) return
  generation++
  loading.value = saving.value = false
  detail.value = undefined
  opinion.value = ''
  sheet.value = undefined
  page.value = 1
  void load()
}, { immediate: true })
function visibleAgain() { if (!document.hidden && ready.value) void load() }
onMounted(() => document.addEventListener('visibilitychange', visibleAgain))
onBeforeUnmount(() => { generation++; document.removeEventListener('visibilitychange', visibleAgain) })
defineExpose({ canLeave: () => !saving.value && !opinion.value.trim() })
</script>

<template>
  <ElectricalDrawingReleaseLayout v-if="drawingReview" approving :pending="saving" :loading="loading" :error="error"
    :number="detail?.packageNumber" :project="!embedded && detail ? `${detail.projectCode} · ${detail.projectName}` : undefined"
    :submitter="detail ? detail.submitterName?.trim() || '姓名待补充' : undefined" :created-at="detail?.createdAt"
    :progress="detail?.approvalProgress" :files="drawingFiles" :note="detail?.changeReason" status="审批中">
    <template #actions>
      <button v-if="!embedded" type="button" class="pdm-secondary-action" :disabled="saving" @click="opinion = ''; emit('back')">返回待办</button>
      <button v-if="!loading" type="button" class="pdm-secondary-action" :disabled="saving" @click="load">{{ ready ? '刷新' : '重新加载' }}</button>
      <slot name="actions" />
      <template v-if="detail">
        <button type="button" class="pdm-danger-action" :disabled="saving || loading" @click="decide('Rejected')">退回</button>
        <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="saving || loading || !progress?.complete" @click="decide('Approved')">{{ saving ? '提交中…' : '通过' }}</button>
      </template>
    </template>
    <template #info>
      <label v-if="detail" class="drawing-opinion">审批意见
        <textarea v-model="opinion" rows="2" maxlength="500" :disabled="saving"
          :placeholder="detail.requireOpinion ? '请填写审批意见' : '退回时请填写原因'" @input="error = ''" />
      </label>
    </template>
    <template #history>
      <slot name="history">
        <template v-if="detail">
          <strong>本次送审</strong>
          <p>{{ detail.packageNumber }}</p>
          <p>{{ detail.stepName || task.stepName }}</p>
        </template>
      </slot>
    </template>
    <template v-if="detail" #review>
      <ReleaseReviewProgress ref="progress" :task-id="task.id" :token="token" assigned />
    </template>
    <template #file="{ file }">
      <button type="button" class="pdm-text-action" :disabled="saving || loading || !progress?.diagrams.some(d => d.versionId === file.versionId)"
        @click="progress?.openPdf(file.versionId)">{{ progress?.diagrams.some(d => d.versionId === file.versionId && d.complete) ? '已查看' : '审阅图纸' }}</button>
      <button type="button" class="pdm-text-action" :disabled="loading || saving" @click="downloadDrawing(file.versionId, file.fileName)">下载图纸</button>
    </template>
  </ElectricalDrawingReleaseLayout>
  <section v-else class="electrical-approval-task" data-review-scope :aria-label="task.electricalApproval ? '电气 BOM 待办审批' : '当前单据审批'" :aria-busy="loading || saving">
    <header>
      <strong>{{ sheet?.step || detail?.stepName || task.stepName || '电气 BOM 审批' }}</strong>
      <button type="button" class="pdm-secondary-action" :disabled="saving" @click="opinion = ''; emit('back')">返回待办</button>
    </header>
    <p v-if="loading" role="status">正在核对本单审批资格和明细…</p>
    <template v-if="ready">
      <ReleaseApprovalProgress v-if="detail?.approvalProgress?.length" :steps="detail.approvalProgress" state="审批中" />
      <template v-if="sheet">
        <strong>{{ task.projectCode }} · {{ task.projectName }} · {{ sheet.title }}</strong>
        <p v-if="sheet.note" class="sheet-note">{{ sheet.note }}</p>
        <label v-for="check in sheet.checklist" :key="check" class="sheet-check"><input v-model="checked" type="checkbox" :value="check" :disabled="saving">{{ check }}</label>
        <div class="electrical-items" tabindex="0" aria-label="本次审批明细">
          <table :data-pdm-min-width="sheet.columns.length >= 6 ? sheet.columns.length * 96 : undefined">
            <thead><tr><th v-for="col in sheet.columns" :key="col">{{ col }}</th></tr></thead>
            <tbody>
              <tr v-for="(row, i) in sheet.rows.slice((page - 1) * pageSize, page * pageSize)" :key="i">
                <td v-for="(cell, j) in row" :key="j">{{ cell || '—' }}</td>
              </tr>
              <tr v-if="!sheet.rows.length"><td :colspan="sheet.columns.length">暂无明细</td></tr>
            </tbody>
          </table>
        </div>
      </template>
      <template v-else-if="detail">
      <div class="approval-summary">
        <strong>{{ detail.projectCode }} · {{ detail.projectName }}</strong>
        <span>{{ detail.packageNumber }} · {{ scopeNames[detail.scope] }}</span>
        <span>提交人 {{ detail.submitterName?.trim() || '姓名待补充' }} · {{ detail.createdAt.slice(0, 10) }}</span>
        <span>
          <template v-if="detail.setSelection?.configuration">{{ detail.setSelection.configuration.name }} · 本批 {{ detail.setSelection.releaseSets }} 套</template>
          <template v-else-if="detail.setSelection?.demandQuantities">按物料发布</template>
          <template v-else>整包倍数 {{ detail.wholeSetMultiplier ?? 1 }}</template>
          · {{ priorities[detail.drawingPriority ?? 'Normal'] ?? '—' }} · 需求日期 {{ detail.drawingRequiredOn?.slice(0, 10) || '未设置' }}
        </span>
      </div>
      <p v-if="detail.changeReason">变更原因 {{ detail.changeReason }}</p>
      <strong>本次电气清单（{{ detail.items.length }} 项）</strong>
      <p v-if="removals">本次确认移除 {{ removals }} 项。<span v-if="removals > (detail.removedItems?.length ?? 0)" role="alert">部分历史明细缺失，请核实移除内容后再审批。</span></p>
      <small v-if="rows.length" class="scroll-hint">左右滑动清单可查看型号、品牌及备注。</small>
      <div class="electrical-items" tabindex="0" aria-label="冻结的电气明细">
        <table data-pdm-min-width="735">
          <thead><tr><th>物料编码</th><th>名称</th><th>数量或操作</th><th>单位</th><th>型号</th><th>品牌</th><th>备注</th></tr></thead>
          <tbody>
            <tr v-for="({ item, removed },index) in rows" :key="item.id ?? index" :data-review-item="item.id">
              <td>{{ item.drawingNumber || '—' }}</td><td>{{ item.name }}</td>
              <td>{{ removed ? '移除' : (detail.setSelection?.demandQuantities?.[item.id ?? ''] ?? item.quantity) }}</td><td>{{ u9UnitName(releaseUnitCode(item.unit)) }}</td>
              <td>{{ item.specification || '—' }}</td><td>{{ item.brand || '—' }}</td><td>{{ item.remark || '—' }}</td>
            </tr>
            <tr v-if="!rows.length"><td colspan="7">本单没有新增电气明细。</td></tr>
          </tbody>
        </table>
      </div>
      </template>
      <nav v-if="pages > 1" aria-label="审批明细分页">
        <button type="button" class="pdm-secondary-action" :disabled="page === 1" @click="page--">上一页</button>
        <span>{{ page }} / {{ pages }}</span>
        <button type="button" class="pdm-secondary-action" :disabled="page >= pages" @click="page++">下一页</button>
      </nav>
      <ReleaseReviewProgress v-if="checkRelease" ref="progress" :task-id="task.id" :token="token" assigned />
      <label>审批意见
        <textarea v-model="opinion" rows="2" maxlength="500" :disabled="saving" :placeholder="detail?.requireOpinion || sheet?.title === '项目奖金' ? '请填写审批意见' : '退回时请填写原因'" @input="error = ''" />
      </label>
    </template>
    <p v-if="error" role="alert" class="pdm-inline-error">{{ error }}</p>
    <footer>
      <button v-if="!loading" type="button" class="pdm-secondary-action" :disabled="saving" @click="load">{{ ready ? '刷新' : '重新加载' }}</button>
      <template v-if="ready">
        <button type="button" class="pdm-danger-action" :disabled="saving || loading" @click="decide('Rejected')">退回</button>
        <button type="button" class="pdm-primary-action" :disabled="saving || loading || (!!checkRelease && !progress?.complete)" @click="decide('Approved')">{{ saving ? '提交中…' : '通过' }}</button>
      </template>
    </footer>
  </section>
</template>

<style scoped>
.drawing-opinion textarea { width: 100%; min-height: 52px; }
.sheet-check{display:flex;align-items:center;gap:6px}
.sheet-note{white-space:pre-line;margin:0}
.electrical-approval-task{display:grid;gap:10px;min-width:0;grid-template-columns:minmax(0,1fr);font-family:var(--pdm-font-ui);font-size:var(--pdm-font-size-body);overflow-wrap:anywhere}
header,footer,nav{display:flex;align-items:center;gap:8px;flex-wrap:wrap;justify-content:flex-end}
header{justify-content:space-between}
strong,th{font-size:var(--pdm-font-size-heading)}
.approval-summary{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,300px),1fr));gap:6px}
.electrical-items{max-height:40vh;overflow:auto}
table{width:100%;border-collapse:collapse;min-width:735px}
th,td{text-align:center;vertical-align:middle;padding:6px;border-bottom:1px solid var(--pdm-border);max-width:230px}
th{position:sticky;top:0;background:var(--pdm-surface)}
label{display:grid;gap:5px}
textarea{padding:8px;border-radius:8px;border:1px solid var(--pdm-container-border,var(--pdm-border));color:inherit;background:var(--pdm-surface);font:inherit;resize:vertical}
p{margin:0}
.scroll-hint{display:none;font-size:var(--pdm-font-size-caption)}
@media(max-width:780px){
  .scroll-hint{display:block}
  .electrical-approval-task button{border-radius:999px}
  .electrical-approval-task textarea{border-radius:8px}
}
</style>
