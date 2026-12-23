<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { maxChildProjects, parseChildProjectPaste } from '../projectDetails'

const props = defineProps<{ disabled?: boolean; pendingCount: number; occupiedNames: readonly string[] }>()
const emit = defineEmits<{ add: [rows: ReturnType<typeof parseChildProjectPaste>['rows']]; cancel: [] }>()
const text = ref('')
const errors = ref<string[]>([])
const duplicates = ref<string[]>([])
const duplicateConfirmed = ref(false)
const input = ref<HTMLTextAreaElement>()

onMounted(() => input.value?.focus())

function clearMessages() {
  errors.value = []
  duplicates.value = []
  duplicateConfirmed.value = false
}

function insertRows() {
  if (props.disabled) return
  const parsed = parseChildProjectPaste(text.value)
  errors.value = parsed.errors
  if (parsed.errors.length) return
  if (!parsed.rows.length) {
    errors.value = ['请粘贴名称和数量。']
    return
  }
  if (props.pendingCount + parsed.rows.length > maxChildProjects) {
    errors.value = [`一批最多填写 ${maxChildProjects} 个子项目，请减少行数。`]
    return
  }
  const names = new Set(props.occupiedNames.map(name => name.trim().toLocaleLowerCase('zh-CN')))
  const repeated = new Set<string>()
  for (const row of parsed.rows) {
    const key = row.name.toLocaleLowerCase('zh-CN')
    if (names.has(key)) repeated.add(row.name)
    names.add(key)
  }
  duplicates.value = [...repeated]
  if (repeated.size && !duplicateConfirmed.value) return
  emit('add', parsed.rows)
}
</script>

<template>
  <div class="pdm-child-project-paste">
    <label>粘贴名称和数量
      <textarea ref="input" v-model="text" rows="4" aria-label="粘贴名称和数量" placeholder="从 Excel 复制名称和数量两列"
        :disabled="disabled" @input="clearMessages"></textarea>
    </label>
    <ul v-if="errors.length" class="pdm-muted" role="alert"><li v-for="error in errors" :key="error">{{ error }}</li></ul>
    <label v-if="duplicates.length" class="pdm-child-project-paste-confirm">
      <input v-model="duplicateConfirmed" type="checkbox" :disabled="disabled">确认保留同名项（{{ duplicates.join('、') }}）
    </label>
    <div class="pdm-child-project-paste-actions">
      <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="disabled || !text.trim() || (!!duplicates.length && !duplicateConfirmed)" @click="insertRows">识别并填入</button>
      <button type="button" class="pdm-secondary-action" :disabled="disabled" @click="emit('cancel')">取消粘贴</button>
    </div>
  </div>
</template>

<style scoped>
.pdm-child-project-paste { display: grid; gap: 8px; padding: 8px 0; }
.pdm-child-project-paste textarea { width: 100%; box-sizing: border-box; resize: vertical; }
.pdm-child-project-paste .pdm-child-project-paste-confirm { display: flex; align-items: center; gap: 6px; overflow-wrap: anywhere; }
.pdm-child-project-paste ul { margin: 0; max-height: 110px; overflow: auto; }
.pdm-child-project-paste-actions { display: flex; flex-wrap: wrap; gap: 10px; }
</style>
