<script setup lang="ts">
import { ref, watch } from 'vue'
import { requestJson } from '../api'
import { ElMessage } from '../statusMessage'
import { setupPath, type MaterialSetup } from '../unreleasedMaterials'
const props = defineProps<{ companyId: string; token: string }>()
const current = ref<MaterialSetup>()
const working = ref(false)
const message = ref('')
let revision = 0
async function refresh(save = false) {
  const id = ++revision
  working.value = true
  message.value = ''
  if (!save) current.value = undefined
  try {
    const result = await requestJson<MaterialSetup>(setupPath,
      save ? { method: 'PUT', body: JSON.stringify(current.value) } : {}, props.token)
    if (id !== revision || result?.companyId !== props.companyId) return
    current.value = result
    if (save) ElMessage.success('未发布物料提醒时间已保存。')
  } catch {
    if (id === revision) message.value = '未能更新提醒时间，请核对权限并重新读取。'
  } finally { if (id === revision) working.value = false }
}
function submit() {
  if (!current.value) return
  const {todoDays:a, popupDays:b, riskDays:c} = current.value.policy
  if (![a,b,c].every(Number.isInteger) || a < 1 || a >= b || b >= c || c > 365) {
    message.value = '请按从小到大填写 1 至 365 之间的整数。'
    return
  }
  void refresh(true)
}
watch(() => [props.companyId, props.token], () => refresh(), { immediate: true })
</script>
<template>
  <section class="material-rules" aria-label="未发布物料提醒时间">
    <h3>未发布物料提醒</h3>
    <p>按系统工作日计时。历史物料有 7 个工作日清理期，项目暂停期间不计时。</p>
    <form v-if="current" @submit.prevent="submit">
      <label>加入待办<input v-model.number="current.policy.todoDays" min="1" max="365" type="number"> 天</label>
      <label>弹窗提醒<input v-model.number="current.policy.popupDays" min="1" max="365" type="number"> 天</label>
      <label>风险预警<input v-model.number="current.policy.riskDays" min="1" max="365" type="number"> 天</label>
      <button type="submit" data-pdm-primary :disabled="working">保存时间</button>
    </form>
    <p v-if="message" role="alert">{{ message }} <button class="pdm-secondary-action" @click="refresh()">重新读取</button></p>
  </section>
</template>
<style scoped>
.material-rules { border-top:1px solid var(--pdm-border); padding-top:12px; font-size:var(--pdm-font-size-body) }
h3 { font-size:var(--pdm-font-size-heading) }
form,label { display:flex; gap:8px; flex-wrap:wrap; align-items:center }
input { width:70px; height:28px; text-align:center; border-radius:999px; background:var(--pdm-surface); color:inherit; border:1px solid var(--pdm-container-border,var(--pdm-border)) }
</style>
