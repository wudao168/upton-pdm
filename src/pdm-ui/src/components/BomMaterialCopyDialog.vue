<script setup lang="ts">
import { computed, onBeforeUnmount, reactive, ref, watch } from 'vue'
import { copyNonStandardBomItem } from '../api'
import { existingProcessHint, isMaterialCopy, manufacturingProcessKey, normalizeProcessValue, originalProcessHint } from '../materialCopy'
import { createClientUuid } from '../clientId'
import { requiresWholeQuantity, u9UnitName } from '../u9Units'
import { userErrorMessage } from '../userErrorMessage'
import type { BomItem } from '../types'

const props = defineProps<{ source: BomItem; materials?: BomItem[]; projectId: string; token: string; multiplier: number; pending: boolean }>()
const emit = defineEmits<{ close: []; created: [row: BomItem] }>()
const original = props.source
const fields = [
  ['name', '物料名称'], ['specification', '型号'], ['material', '材质'],
  ['surfaceTreatment', '表面处理'], ['heatTreatment', '热处理'],
] as const
const form = reactive({
  name: original.name, specification: original.specification || '', material: original.material || '',
  surfaceTreatment: original.surfaceTreatment || '', heatTreatment: original.heatTreatment || '', quantity: 1,
})
const whole = requiresWholeQuantity(original.unit)
const unit = u9UnitName(original.unit)
const busy = ref(false)
const error = ref('')
const processConfirmed = ref(false)
const materialChanged = computed(() => normalizeProcessValue(form.material) !== normalizeProcessValue(original.material))
const confirmProcess = computed(() => materialChanged.value && !processConfirmed.value)
const process = computed(() => manufacturingProcessKey(form))
watch(process, () => { processConfirmed.value = false }, { flush: 'sync' })
let active = true
let requestId = ''
let requested = ''
onBeforeUnmount(() => { active = false })
const issue = computed(() => {
  const missing = fields.find(([key]) => ['', '-', '—'].includes(form[key].trim()))
  if (missing) return `请填写${missing[1]}`
  if (form.material.trim() === '无') return '请填写实际材质'
  if (!Number.isFinite(form.quantity) || form.quantity <= 0) return '单套数量必须大于 0'
  if (whole && !Number.isInteger(form.quantity)) return '计件数量必须填写整数'
  if (Number(form.quantity.toFixed(4)) !== form.quantity) return '单套数量最多保留 4 位小数'
  if (process.value === manufacturingProcessKey(original)) return originalProcessHint
  if (props.materials?.some(item => isMaterialCopy(item) && !item.pendingRemoval
    && item.sourceDocumentId === original.sourceDocumentId && item.sourceConfiguration === original.sourceConfiguration
    && process.value === manufacturingProcessKey(item))) return existingProcessHint
  return ''
})
async function save() {
  if (busy.value || props.pending || issue.value || confirmProcess.value || !original.id) return
  busy.value = true
  error.value = ''
  try {
    // 网络中断后重试同一份表单时复用请求标识，防止重复新增。
    const payload = JSON.stringify(form)
    if (payload !== requested) {
      requestId = createClientUuid()
      requested = payload
    }
    const item = await copyNonStandardBomItem(props.projectId, {
      ...form, sourceBomItemId: original.id, requestId, processConfirmed: processConfirmed.value,
    }, props.token)
    if (active) emit('created', item)
  } catch (cause) {
    error.value = userErrorMessage(cause instanceof Error ? cause.message : '复制失败，请刷新后重试。')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <el-dialog :model-value="true" title="复制为新物料" width="min(520px, 92vw)" append-to-body
    :close-on-click-modal="false" :close-on-press-escape="!busy" :show-close="!busy" @close="emit('close')">
    <form class="bom-copy" @submit.prevent="save" @input="error = ''">
      <p class="wide">原件　{{ original.drawingNumber }} · {{ original.name }}</p>
      <label v-for="[key, label] in fields" :key="key" :class="{ wide: key === 'name' }">
        {{ label }}
        <input v-model.trim="form[key]" :aria-label="label" :disabled="busy" required
          :placeholder="key === 'surfaceTreatment' || key === 'heatTreatment' ? '无处理请填写“无”' : undefined">
      </label>
      <label>单套数量（{{ unit }}）
        <input v-model.number="form.quantity" type="number" aria-label="单套数量" :disabled="busy"
          :min="whole ? 1 : 0.0001" :step="whole ? 1 : 0.0001" required>
      </label>
      <p class="total">整套倍率 ×{{ multiplier }}　总量 {{ form.quantity > 0 ? Number((form.quantity * multiplier).toFixed(4)) : '—' }} {{ unit }}</p>
      <div v-if="materialChanged" class="wide process-review">
        <p class="process-notice" role="status">材质已变更，请重新核对表面处理和热处理要求。无需处理时请填写“无”。</p>
        <p class="hint">原件工艺　表面处理 {{ original.surfaceTreatment || '—' }} · 热处理 {{ original.heatTreatment || '—' }}</p>
        <label class="process-confirmation">
          <input v-model="processConfirmed" type="checkbox" :disabled="busy">
          <span>我已确认当前材质的表面处理和热处理要求</span>
        </label>
      </div>
      <p class="wide hint">复制件沿用原图尺寸。图纸同版时，原件和不同工艺的复制件可一起或分别增补，数量独立计算。审批通过后，各物料按自己的料号生成生产 PDF。图纸升版时须选全关联物料。</p>
      <p v-if="error || issue" class="wide problem" role="alert">{{ error || issue }}</p>
      <footer class="wide">
        <button type="button" class="pdm-secondary-action" :disabled="busy" @click="emit('close')">取消</button>
        <button type="submit" class="pdm-primary-action" :disabled="busy || pending || !!issue || confirmProcess">{{ busy ? '保存中…' : '确认新增' }}</button>
      </footer>
    </form>
  </el-dialog>
</template>

<style scoped>
.bom-copy { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:12px; font-size:var(--pdm-font-size-body); }
.bom-copy .wide { grid-column:1/-1; }
.bom-copy p { margin:0; line-height:1.6; overflow-wrap:anywhere; }
.bom-copy label { display:grid; gap:4px; }
.bom-copy input:not([type=checkbox]) { min-width:0; width:100%; box-sizing:border-box; height:28px; border:1px solid var(--pdm-container-border,var(--pdm-border)); border-radius:8px; padding-inline:10px; background:var(--pdm-surface); color:inherit; font:inherit; }
.bom-copy input[type=number] { border-radius:999px; }
.bom-copy input:is(:hover,:focus) { border-color:var(--el-color-primary); }
.bom-copy .total { align-self:end; padding-bottom:4px; }
.bom-copy .hint { font-size:var(--pdm-font-size-caption); }
.bom-copy .process-review { display:grid; gap:4px; }
.bom-copy .process-notice { font-weight:600; }
.bom-copy .process-confirmation { display:flex; align-items:center; gap:6px; }
.bom-copy .process-confirmation input { margin:0; }
.bom-copy .problem { color:var(--el-color-danger); }
.bom-copy footer { display:flex; justify-content:flex-end; gap:8px; }
@media(max-width:480px){ .bom-copy { grid-template-columns:minmax(0,1fr); } }
</style>
