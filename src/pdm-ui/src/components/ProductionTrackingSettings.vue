<script setup lang="ts">
import { ref, watch } from 'vue'
import { readProductionTrackingSettings, saveProductionTrackingSettings } from '../api'
import { userErrorMessage } from '../userErrorMessage'
import type { ProductionTrackingSettings } from '../productionTracking'

const props = defineProps<{ token: string }>()
const settings = ref<ProductionTrackingSettings>()
const enabled = ref(false), busy = ref(false), error = ref(''), notice = ref('')
async function update(save = false) {
  const token = props.token
  if (!token || busy.value) return
  error.value = notice.value = ''
  busy.value = true
  try {
    const result = save && settings.value
      ? await saveProductionTrackingSettings(enabled.value, settings.value.rowVersion, token)
      : await readProductionTrackingSettings(token)
    if (token !== props.token) return
    settings.value = result
    enabled.value = result.enabled
    if (save) notice.value = '设置已保存。'
  } catch (cause) {
    if (token === props.token) error.value = userErrorMessage(cause instanceof Error ? cause.message : '操作失败，请刷新设置后重试。')
  } finally { if (token === props.token) busy.value = false }
}
watch(() => props.token, () => { settings.value = undefined; busy.value = false; void update() }, { immediate: true })
</script>

<template>
  <section class="tracking-settings pdm-panel" aria-label="制造跟踪设置">
    <div>
      <label><input v-model="enabled" type="checkbox" :disabled="busy || !settings" @change="notice = ''">新发布包启用制造跟踪</label>
      <p>仅影响当前公司后续新发布的生产包。关闭后新包转为线下执行，已有发布包保持原状态。</p>
    </div>
    <p v-if="error" role="alert">{{ error }}</p>
    <p v-else-if="notice" role="status">{{ notice }}</p>
    <button class="pdm-secondary-action" type="button" :disabled="busy" @click="update()">刷新设置</button>
    <button class="pdm-primary-action" type="button" :disabled="busy || !settings || settings.enabled === enabled" @click="update(true)">保存设置</button>
  </section>
</template>

<style scoped>
.tracking-settings{display:flex;flex-wrap:wrap;align-items:center;gap:8px;padding:10px;font-size:var(--pdm-font-size-body)}
.tracking-settings div{margin-right:auto}
.tracking-settings label{display:flex;align-items:center;gap:6px;font-weight:600}
.tracking-settings p{margin:4px 0 0;color:var(--pdm-muted)}
.tracking-settings [role=alert]{color:var(--pdm-danger)}
</style>
