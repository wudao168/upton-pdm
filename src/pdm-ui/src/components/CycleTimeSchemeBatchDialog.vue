<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue'
import type { CycleTimeSchemePatch } from '../designTools/cycleTimeHistory'

defineProps<{ count: number; saving: boolean }>()
const open = defineModel<boolean>({ required: true })
const emit = defineEmits<{ submit: [changes: CycleTimeSchemePatch] }>()

const fields = reactive({ productName: false, requiredCycleTime: false, notes: false })
const form = reactive({ productName: '', requiredCycleTime: '', notes: '' })
const error = ref('')
const hasChanges = computed(() => Object.values(fields).some(Boolean))

watch(open, (visible) => {
  if (!visible) return
  Object.assign(fields, { productName: false, requiredCycleTime: false, notes: false })
  Object.assign(form, { productName: '', requiredCycleTime: '', notes: '' })
  error.value = ''
})
watch([() => fields.requiredCycleTime, () => form.requiredCycleTime], () => { error.value = '' })

function submit() {
  if (!hasChanges.value) return
  const required = form.requiredCycleTime.trim()
  if (fields.requiredCycleTime && required !== '' && (!Number.isFinite(Number(required)) || Number(required) <= 0)) {
    error.value = '要求节拍须为大于 0 的秒数。'
    return
  }
  const changes: CycleTimeSchemePatch = {}
  if (fields.productName) changes.productName = form.productName.trim()
  if (fields.requiredCycleTime) changes.requiredCycleTime = required
  if (fields.notes) changes.notes = form.notes
  emit('submit', changes)
}
</script>

<template>
  <el-dialog
    v-model="open"
    title="批量编辑节拍方案"
    width="min(520px, calc(100vw - 24px))"
    :close-on-click-modal="false"
    :close-on-press-escape="!saving"
    :show-close="!saving"
    append-to-body
  >
    <form id="cycle-time-scheme-batch-form" class="cycle-scheme-batch" @submit.prevent="submit">
      <p>已选 {{ count }} 条。勾选要修改的字段，留空会清除该字段。</p>
      <div class="cycle-scheme-batch__field">
        <el-checkbox v-model="fields.productName" :disabled="saving">产品名称</el-checkbox>
        <el-input v-model="form.productName" aria-label="批量产品名称" maxlength="255" :disabled="!fields.productName || saving" />
      </div>
      <div class="cycle-scheme-batch__field">
        <el-checkbox v-model="fields.requiredCycleTime" :disabled="saving">要求节拍</el-checkbox>
        <el-input
          v-model="form.requiredCycleTime"
          aria-label="批量要求节拍（秒）"
          inputmode="decimal"
          maxlength="64"
          :disabled="!fields.requiredCycleTime || saving"
        >
          <template #suffix>秒</template>
        </el-input>
      </div>
      <div class="cycle-scheme-batch__field">
        <el-checkbox v-model="fields.notes" :disabled="saving">节拍说明</el-checkbox>
        <el-input v-model="form.notes" aria-label="批量节拍说明" type="textarea" :rows="3" maxlength="12000" :disabled="!fields.notes || saving" />
      </div>
      <p v-if="error" class="cycle-scheme-batch__error" role="alert">{{ error }}</p>
    </form>
    <template #footer>
      <button type="button" class="pdm-secondary-action" :disabled="saving" @click="open = false">取消</button>
      <button type="submit" class="pdm-primary-action" data-pdm-primary form="cycle-time-scheme-batch-form" :disabled="saving || !hasChanges">
        {{ saving ? '保存中…' : '保存' }}
      </button>
    </template>
  </el-dialog>
</template>

<style scoped>
.cycle-scheme-batch { display:grid; gap:12px; }
.cycle-scheme-batch p { margin:0; }
.cycle-scheme-batch__field { display:grid; gap:2px; min-width:0; }
.cycle-scheme-batch__error { color:var(--pdm-danger); }
</style>
