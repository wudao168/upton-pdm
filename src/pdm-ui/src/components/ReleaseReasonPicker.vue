<script setup lang="ts">
import { computed, ref, useId, watch } from 'vue'
import { releaseReasonCategoryLabel, releaseReasonLabel } from '../releaseChangeReasons'

const selected = defineModel<string[]>({ required: true })
const other = defineModel<string>('other', { required: true })
const props = defineProps<{
  groups: { category: string; reasons: { value: string; label: string }[] }[]
  availability: { allowed: boolean; status: string; used: number; active: number; maximum: number | null; validUntil: string }
  disabledReason: (value: string) => boolean
  pending?: boolean
  outsideLink?: boolean
  legacyWarning?: string
}>()
defineEmits<{ createOutside: [] }>()

const id = useId()
const formal = '正式补充'
const active = ref('')
const options = computed(() => new Map(props.groups.flatMap(g => g.reasons).map(item =>
  [item.value, releaseReasonLabel(item.value, item.label)])))
const tabs = computed(() => props.groups.filter(g => g.category !== formal && g.reasons.length))
const counts = computed(() => {
  const values = new Set(selected.value)
  return new Map(tabs.value.map(group => [group.category, group.reasons.filter(item => values.has(item.value)).length]))
})
const disabled = (key: string) => props.pending || props.disabledReason(key)
const unavailable = computed(() => selected.value.some(key => !options.value.has(key)))
const chipText = (key: string) => options.value.get(key) || releaseReasonLabel(key, key.split(' / ').slice(-1)[0])

watch(tabs, next => {
  if (!next.some(g => g.category === active.value)) {
    active.value = (next.find(group => counts.value.get(group.category)) ?? next[0])?.category ?? ''
  }
}, { immediate: true })

function switchTab(event: KeyboardEvent, index: number) {
  const total = tabs.value.length
  if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return
  event.preventDefault()
  const next = event.key === 'Home' ? 0 : event.key === 'End' ? total - 1
    : (index + (event.key === 'ArrowRight' ? 1 : -1) + total) % total
  active.value = tabs.value[next].category
  const list = (event.currentTarget as HTMLButtonElement).parentElement
  list?.querySelectorAll<HTMLButtonElement>('[role="tab"]')[next]?.focus()
}
</script>

<template>
  <div class="release-reasons">
    <div class="release-change-reason-picker" role="group" aria-label="变更原因">
      <div class="reason-heading">
        <strong>变更原因</strong><small aria-live="polite">已选 {{ selected.length }} 项</small>
        <label v-if="options.has(formal)" :title="availability.status">
          <input v-model="selected" type="checkbox" :value="formal" :disabled="disabled(formal)" aria-label="变更原因 正式补充">
          {{ options.get(formal) }}
          <small v-if="availability.allowed" :aria-label="availability.status">
            {{ availability.used + availability.active }} / {{ availability.maximum ?? '不限' }}
          </small>
        </label>
      </div>
      <small v-if="options.has(formal)" :class="{
        'reason-sr': availability.allowed && !availability.validUntil && !availability.active,
        'reason-alert': !availability.allowed,
      }">{{ availability.status }}</small>
      <div v-if="tabs.length" role="tablist" class="reason-tabs" aria-label="变更原因分类">
        <button v-for="(group, i) in tabs" :id="id + '-tab-' + i" :key="group.category" type="button" role="tab"
          :aria-selected="active === group.category" :tabindex="active === group.category ? 0 : -1"
          :aria-controls="id + '-panel-' + i" :aria-label="releaseReasonCategoryLabel(group.category) + '，已选 ' + counts.get(group.category) + ' 项'"
          @click="active = group.category" @keydown="switchTab($event, i)">
          {{ releaseReasonCategoryLabel(group.category).replace(/问题$|原因$/, '') }}
          <span v-if="counts.get(group.category)">{{ counts.get(group.category) }}</span>
        </button>
      </div>
      <div v-for="(group, i) in tabs" v-show="active === group.category" :id="id + '-panel-' + i" :key="group.category"
        class="release-change-reason-group" role="tabpanel" :aria-labelledby="id + '-tab-' + i">
        <strong class="reason-sr">{{ releaseReasonCategoryLabel(group.category) }}</strong>
        <label v-for="item in group.reasons" :key="item.value">
          <input v-model="selected" type="checkbox" :value="item.value" :disabled="disabled(item.value)" :aria-label="'变更原因 ' + item.value">
          <span>{{ options.get(item.value) }}</span>
        </label>
      </div>
      <input v-if="selected.includes('其他')" v-model.trim="other" class="release-other-reason-input" :disabled="pending"
        maxlength="200" placeholder="请填写具体原因（必填）" aria-label="其他具体原因">
      <div class="release-change-reason-summary" aria-label="已选原因">
        <small v-if="!selected.length">{{ options.size ? '请至少选择一项' : '未配置变更原因，请联系管理员。' }}</small>
        <button v-for="key in selected" :key="key" type="button" :aria-label="'取消选择' + chipText(key)" :disabled="pending"
          @click="selected = selected.filter(reason => reason !== key)">
          {{ chipText(key) }}<span aria-hidden="true">×</span>
        </button>
      </div>
      <small v-if="legacyWarning || unavailable" class="reason-alert" role="alert">
        {{ legacyWarning || '原原因已停用，请移除后重新选择。' }}
      </small>
      <div v-else-if="!tabs.some(g => g.category === '其他')" class="reason-outside">
        <button v-if="outsideLink" type="button" class="pdm-text-action" :disabled="pending" @click="$emit('createOutside')">计划外购买</button>
        <small v-else>维修、补订、备件请用「计划外购买」</small>
      </div>
    </div>
  </div>
</template>

<style scoped>
.release-reasons { border-top: 1px solid var(--pdm-container-border, var(--pdm-border)); padding-top: 8px; min-width: 0; }
.release-change-reason-picker { display: grid; gap: 6px; color: var(--pdm-text); }
.release-change-reason-picker small, .reason-tabs, .release-change-reason-summary, .reason-outside { color: var(--pdm-muted); font-size: var(--pdm-font-size-caption); }
.reason-heading, .release-change-reason-summary { display: flex; align-items: center; flex-wrap: wrap; gap: 5px; }
.reason-heading strong { font-size: var(--pdm-font-size-heading); }
.reason-heading label { margin-inline-start: auto; }
.release-reasons button { display: inline-flex; align-items: center; justify-content: center; gap: 4px; border: 0; font: inherit; color: inherit; background: transparent; padding: 0; min-width: 0; }
.release-reasons button:focus-visible { outline: 2px solid var(--pdm-theme-accent); outline-offset: 1px; }
.reason-tabs { display: flex; flex-wrap: wrap; }
.reason-tabs button { flex: 1 0 auto; min-height: var(--pdm-tab-secondary); }
.reason-tabs button[aria-selected="true"] { font-weight: 600; }
.reason-tabs span, .release-change-reason-summary button { background: var(--pdm-theme-accent-soft); color: var(--pdm-green); }
.reason-tabs span { font-weight: 600; padding: 0 4px; border-radius: 5px; }
.release-change-reason-group { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100px,100%), 1fr)); gap: 2px 6px; }
.release-reasons label { display: flex; align-items: center; gap: 4px; min-width: 0; min-height: 22px; line-height: 1.4; cursor: pointer; overflow-wrap: anywhere; }
.release-reasons input[type="checkbox"] { flex: none; width: 13px; height: 13px; margin: 0; accent-color: var(--pdm-theme-accent); }
.release-reasons label:has(:checked), .reason-tabs button[aria-selected="true"], .reason-heading > small, .release-reasons button:hover, .reason-outside button { color: var(--pdm-green); }
.release-reasons label:has(:checked) { font-weight: 600; }
.release-reasons label:has(:disabled), .release-reasons button:disabled { color: var(--pdm-muted); cursor: not-allowed; opacity: .7; }
.release-other-reason-input { width: 100%; min-width: 0; height: var(--pdm-control-height); padding-inline: 7px; color: var(--pdm-text); background: var(--pdm-surface); border-radius: 8px; border: 1px solid var(--pdm-container-border, var(--pdm-border)); }
.release-change-reason-summary button { padding: 2px 7px; border-radius: 999px; min-height: 23px; overflow-wrap: anywhere; }
.release-change-reason-summary button:hover { box-shadow: inset 0 0 0 1px var(--pdm-theme-accent); }
.release-change-reason-summary span { font-size: var(--pdm-font-size-body); }
.release-reasons .reason-alert { color: var(--pdm-danger); }
.reason-sr { position: absolute; clip-path: inset(50%); width: 1px; height: 1px; overflow: hidden; white-space: nowrap; }
</style>
