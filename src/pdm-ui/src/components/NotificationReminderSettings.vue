<script setup lang="ts">
import { computed, onUnmounted, ref, watch } from 'vue'
import { getNotificationReminderSettings, saveNotificationReminderSettings } from '../api'
import type { NotificationReminderRule, NotificationReminderSettings, NotificationReminderType } from '../notificationReminders'
import { ElMessage } from '../statusMessage'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{ token: string; companyId: string; scope: 'company' | 'personal' }>()
const emit = defineEmits<{ changed: [] }>()
const current = ref<NotificationReminderSettings>()
const groups = computed(() => {
  const entries = new Map<string, NotificationReminderType[]>()
  for (const type of current.value?.messageTypes ?? []) {
    if (!entries.has(type.group)) entries.set(type.group, [])
    entries.get(type.group)!.push(type)
  }
  return [...entries]
})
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
      <p class="notification-help">勾选后，符合接收范围的消息会额外弹窗。审批和待办按业务规则生成。</p>
      <div v-if="scope === 'company'" class="notification-directory" role="region" aria-label="通知类型目录" tabindex="0">
        <table class="pdm-table">
          <thead><tr><th scope="col">通知类型</th><th scope="col">触发时机</th><th scope="col">接收人</th><th scope="col">现有渠道</th><th scope="col">右下角弹窗</th></tr></thead>
          <tbody v-for="[group, types] in groups" :key="group">
            <tr class="notification-group"><th scope="rowgroup" colspan="5">{{ group }}</th></tr>
            <tr v-for="type in types" :key="type.code">
              <th scope="row">{{ type.name }}</th><td>{{ type.trigger }}</td><td>{{ type.recipients }}</td><td>{{ type.delivery }}</td>
              <td>
                <input v-if="type.canPopup" type="checkbox" :aria-label="type.name + '弹窗'"
                  :disabled="saving || usingDefaults || !effectiveRule?.enabled"
                  :checked="effectiveRule?.messageTypes.includes(type.code)" @change="toggleType(type.code)" />
                <span v-else>按业务渠道</span>
              </td>
            </tr>
          </tbody>
        </table>
      </div>
      <fieldset v-else :disabled="saving || usingDefaults || !effectiveRule?.enabled" class="notification-personal" aria-label="个人弹窗消息类型">
        <template v-for="[group, types] in groups" :key="group">
          <details v-if="types.some(type => type.canPopup)" open>
            <summary>{{ group }}</summary>
            <label v-for="type in types.filter(item => item.canPopup)" :key="type.code" class="pdm-notification-settings__option">
              <input type="checkbox" :checked="effectiveRule?.messageTypes.includes(type.code)" @change="toggleType(type.code)" />
              {{ type.name }}
            </label>
          </details>
        </template>
      </fieldset>
      <div class="notification-save"><button type="submit" data-pdm-primary :disabled="saving">{{ saving ? '保存中' : '保存' }}</button></div>
    </form>
  </section>
</template>

<style scoped>
.pdm-notification-settings { padding: 16px; }
.pdm-notification-settings h3 { margin: 0 0 14px; }
.pdm-notification-settings fieldset { min-width: 0; margin: 0 0 16px; padding: 0; border: 0; }
.pdm-notification-settings__options { display: flex; flex-wrap: wrap; gap: 12px 24px; }
.pdm-notification-settings__option { display: flex; align-items: center; gap: 8px; min-height: 28px; }
.pdm-notification-settings input[type="checkbox"] { accent-color: var(--pdm-primary); }
.notification-help { margin: 0 0 10px; color: var(--pdm-muted); }
.notification-directory { max-height: min(57vh, 580px); overflow: auto; border: 1px solid var(--pdm-container-border, var(--pdm-border)); }
.notification-directory table { width: 100%; min-width: 670px; border-collapse: separate; border-spacing: 0; font-size: var(--pdm-font-size-body); }
.notification-directory th,.notification-directory td { padding: 8px; border-bottom: 1px solid var(--pdm-border); text-align: center; vertical-align: middle; }
.notification-directory thead th { position: sticky; top: 0; background: var(--pdm-surface); z-index: 1; white-space: nowrap; }
.notification-group th { background: var(--pdm-surface-muted, var(--pdm-bg)); }
.notification-personal { display: grid; grid-template-columns: repeat(auto-fit, minmax(150px, 1fr)); gap: 12px; }
.notification-personal summary { font-weight: 600; padding-block: 5px; cursor: pointer; }
.notification-save { margin-block-start: 12px; }
.pdm-notification-settings__error { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; margin-block-end: 12px; }
</style>
