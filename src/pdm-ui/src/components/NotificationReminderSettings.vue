<script setup lang="ts">
import MaterialReminderSettings from './MaterialReminderSettings.vue'
import { computed, onUnmounted, ref, watch } from 'vue'
import { getNotificationReminderSettings, saveNotificationReminderSettings } from '../api'
import type { NotificationReminderRule, NotificationReminderSettings } from '../notificationReminders'
import { ElMessage } from '../statusMessage'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{ token: string; companyId: string; scope: 'company' | 'personal' }>()
const emit = defineEmits<{ changed: [] }>()
const current = ref<NotificationReminderSettings>()
const popupTypes = computed(() => current.value?.messageTypes
  .filter(t => ['bom-published', 'drawing-rework', 'edit-handoff', 'system', 'project-todo', 'bom-unreleased'].includes(t.code))
  .map(t => t.code === 'project-todo' ? { ...t, name: '计划变更' } : t) ?? [])
const loading = ref(false)
const saving = ref(false)
const error = ref('')
const useCompanyDefaults = ref(true)
const enabled = ref(true)
const selectedTypes = ref<string[]>([])
let requestId = 0

const usingDefaults = computed(() => props.scope === 'personal' && useCompanyDefaults.value)
const activePreference = computed(() => current.value?.[props.scope])
const effectiveRule = computed(() => usingDefaults.value
  ? current.value?.company.rule
  : { enabled: enabled.value, messageTypes: selectedTypes.value })

function apply(value: NotificationReminderSettings) {
  current.value = value
  const rule = value[props.scope].rule
  useCompanyDefaults.value = !rule
  const selected = rule ?? value.company.rule
  enabled.value = selected?.enabled ?? false
  selectedTypes.value = [...(selected?.messageTypes ?? [])]
}

function report(cause: unknown, fallback: string) {
  error.value = cause instanceof Error ? userErrorMessage(cause.message) : fallback
}

async function load() {
  const id = ++requestId
  current.value = undefined
  error.value = ''
  saving.value = false
  if (!props.token || !props.companyId) {
    loading.value = false
    error.value = '请选择当前公司后再读取消息提醒设置。'
    return
  }

  loading.value = true
  try {
    const value = await getNotificationReminderSettings(props.token, props.companyId)
    if (id === requestId) apply(value)
  } catch (cause) {
    if (id === requestId) report(cause, '读取消息提醒设置失败。')
  } finally {
    if (id === requestId) loading.value = false
  }
}

async function save() {
  if (!current.value || !activePreference.value || saving.value) return
  const id = requestId
  const rule: NotificationReminderRule | null = usingDefaults.value
    ? null
    : { enabled: enabled.value, messageTypes: [...selectedTypes.value] }
  saving.value = true
  error.value = ''
  try {
    const value = await saveNotificationReminderSettings(props.token, props.companyId, props.scope, activePreference.value.rowVersion, rule)
    if (id !== requestId) return
    apply(value)
    emit('changed')
    ElMessage.success('消息提醒设置已保存')
  } catch (cause) {
    if (id === requestId) report(cause, '保存消息提醒设置失败。')
  } finally {
    if (id === requestId) saving.value = false
  }
}

function toggleType(code: string) {
  selectedTypes.value = selectedTypes.value.includes(code)
    ? selectedTypes.value.filter(value => value !== code)
    : [...selectedTypes.value, code]
}

watch(() => [props.token, props.companyId, props.scope], load, { immediate: true })
onUnmounted(() => { requestId++ })
</script>

<template>
  <section class="pdm-notification-settings" aria-label="消息提醒设置">
    <p v-if="loading" role="status">正在读取消息提醒设置…</p>
    <div v-if="error" class="pdm-notification-settings__error" role="alert">
      <span>{{ error }}</span>
      <button type="button" class="pdm-secondary-action" :disabled="saving" @click="load">重新读取</button>
    </div>
    <form v-if="current" @submit.prevent="save">
      <h3 v-if="scope === 'company'">公司默认弹窗</h3>
      <fieldset :disabled="saving" class="pdm-notification-settings__options">
        <label v-if="scope === 'personal'" class="pdm-notification-settings__option">
          <input v-model="useCompanyDefaults" type="checkbox" />
          使用公司默认
        </label>
        <label class="pdm-notification-settings__option">
          <input type="checkbox" :checked="effectiveRule?.enabled" :disabled="usingDefaults" @change="enabled = !enabled" />
          启用右下角消息弹窗
        </label>
      </fieldset>
      <fieldset :disabled="saving || usingDefaults || !effectiveRule?.enabled" class="pdm-notification-settings__types">
        <legend>弹窗消息类型</legend>
        <p>常规待办和审批可在「我的待办」中查看。勾选「BOM 发布完成」后，符合接收范围的发布消息也会显示弹窗。</p>
        <label v-for="type in popupTypes" :key="type.code" class="pdm-notification-settings__option">
          <input type="checkbox" :checked="effectiveRule?.messageTypes.includes(type.code)" @change="toggleType(type.code)" />
          {{ type.name }}
        </label>
      </fieldset>
      <button type="submit" data-pdm-primary :disabled="saving">{{ saving ? '保存中' : '保存' }}</button>
    </form>
    <MaterialReminderSettings v-if="scope === 'company' && token && companyId" :token="token" :company-id="companyId" />
  </section>
</template>

<style scoped>
.pdm-notification-settings { padding: 16px; }
.pdm-notification-settings h3 { margin: 0 0 14px; }
.pdm-notification-settings fieldset { min-width: 0; margin: 0 0 16px; padding: 0; border: 0; }
.pdm-notification-settings__options { display: flex; flex-wrap: wrap; gap: 12px 24px; }
.pdm-notification-settings legend { margin-block-end: 8px; font-weight: 600; }
.pdm-notification-settings__types { display: grid; grid-template-columns: repeat(auto-fit, minmax(144px, 1fr)); gap: 8px 16px; }
.pdm-notification-settings__option { display: flex; align-items: center; gap: 8px; min-height: 28px; }
.pdm-notification-settings__option input { accent-color: var(--pdm-primary); }
.pdm-notification-settings__error { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin-block-end: 12px; }
</style>
