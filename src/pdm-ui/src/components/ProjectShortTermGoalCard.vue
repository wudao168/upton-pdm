<script setup lang="ts">
import { ref, useId, watch } from 'vue'
import { ElMessage } from '../statusMessage'
import { PdmApiError, readProjectShortTermGoal, saveProjectShortTermGoal } from '../api'
import type { ProjectShortTermGoal } from '../api'

const props = defineProps<{ projectId: string; token: string; canEdit: boolean }>()
const formId = useId()
const goal = ref<ProjectShortTermGoal | null>(null)
const draft = ref({ content: '', dueDate: '', expectedRowVersion: 0 })
const editing = ref(false)
const saving = ref(false)
const loading = ref(false)
const loadError = ref(false)
const saveError = ref('')
let request: AbortController | undefined
let context = 0
defineExpose({ hasOpenPanel: () => editing.value })

async function load() {
  request?.abort()
  const read = request = new AbortController()
  loading.value = true
  loadError.value = false
  try {
    const value = await readProjectShortTermGoal(props.projectId, props.token, read.signal)
    if (!read.signal.aborted) goal.value = value
  } catch {
    if (!read.signal.aborted) loadError.value = true
  } finally {
    if (!read.signal.aborted) loading.value = false
  }
}
watch([() => props.projectId, () => props.token], (_current, _previous, onCleanup) => {
  context++
  editing.value = false
  saving.value = false
  goal.value = null
  void load()
  onCleanup(() => { context++; request?.abort() })
}, { immediate: true })
watch(() => props.canEdit, allowed => { if (!allowed) editing.value = false })

function open() {
  if (loadError.value) { void load(); return }
  if (!props.canEdit || loading.value) return
  draft.value = { content: goal.value?.content ?? '', dueDate: goal.value?.dueDate ?? '', expectedRowVersion: goal.value?.rowVersion ?? 0 }
  saveError.value = ''
  editing.value = true
}

async function save() {
  if (!props.canEdit || saving.value) return
  const { content, dueDate, expectedRowVersion } = draft.value
  if (!content.trim() || !dueDate) { saveError.value = '请填写目标内容和目标完成日期。'; return }
  saveError.value = ''
  saving.value = true
  const savingContext = context
  try {
    const value = await saveProjectShortTermGoal(props.projectId, { content: content.trim(), dueDate, expectedRowVersion }, props.token)
    if (savingContext !== context) return
    goal.value = value
    editing.value = false
    ElMessage.success('短期目标已保存并加入待办。')
  } catch (reason) {
    if (savingContext !== context) return
    saveError.value = reason instanceof PdmApiError && reason.status === 409 ? '短期目标已被修改，请取消后重新打开确认。'
      : reason instanceof PdmApiError && reason.status === 403 ? '当前账号没有设置该项目短期目标的权限。'
      : reason instanceof PdmApiError && reason.status === 400 && /[\u3400-\u9fff]/.test(reason.message) ? reason.message : '短期目标暂未保存，请重试。'
    if (reason instanceof PdmApiError && reason.status === 409) void load()
  } finally {
    if (savingContext === context) saving.value = false
  }
}
</script>

<template>
  <component :is="canEdit || loadError ? 'button' : 'div'" class="pdm-stat-card pdm-stat-card--compact wr-metric-card wr-goal-card" :type="canEdit || loadError ? 'button' : undefined"
    :aria-label="loadError ? '重试读取短期目标' : canEdit ? '短期目标设置' : '短期目标'"
    :aria-busy="loading" :disabled="canEdit && loading" @click="open">
    <span class="pdm-stat-card__heading">
      <span class="wr-goal-card__content" :title="goal?.content">{{ loadError ? '读取失败，点击重试' : loading ? '正在读取…' : goal?.content || '短期目标设置' }}</span>
    </span>
    <strong v-if="goal"><time :datetime="goal.dueDate">{{ goal.dueDate }}</time></strong>
  </component>
  <el-dialog v-model="editing" title="设置短期目标" width="min(480px, 94vw)" :close-on-click-modal="!saving" :close-on-press-escape="!saving" :show-close="!saving">
    <form :id="formId" class="wr-goal-form" @submit.prevent="save">
      <label>目标内容<textarea v-model="draft.content" maxlength="1000" rows="3" required :disabled="saving" /></label>
      <label>
        目标完成日期
        <el-date-picker v-model="draft.dueDate" aria-label="目标完成日期" type="date" value-format="YYYY-MM-DD"
          placeholder="请选择日期" class="wr-goal-form__date" :disabled="saving" />
      </label>
      <p v-if="saveError" role="alert">{{ saveError }}</p>
    </form>
    <template #footer>
      <button type="button" class="pdm-secondary-action" :disabled="saving" @click="editing = false">取消</button>
      <button type="submit" class="pdm-primary-action" :form="formId" :disabled="saving">保存目标</button>
    </template>
  </el-dialog>
</template>

<style scoped>
.wr-goal-card { width: 100%; }
button.wr-goal-card { cursor: pointer; }
button.wr-goal-card:focus-visible { outline: 2px solid var(--pdm-theme-accent); outline-offset: 2px; }
.wr-goal-card > .pdm-stat-card__heading { max-width: 100%; }
.wr-goal-card__content { min-width: 0; white-space: pre-line; overflow-wrap: anywhere; }
.wr-goal-form, .wr-goal-form label { display: grid; gap: 8px; }
.wr-goal-form { gap: 12px; }
.wr-goal-form textarea, .wr-goal-form .wr-goal-form__date { width: 100%; min-width: 0; }
.wr-goal-form p { color: var(--pdm-danger); margin: 0; }
</style>
