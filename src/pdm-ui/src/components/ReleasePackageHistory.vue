<script setup lang="ts">
import type { ReleasePackageSummary } from '../types'
import { outsideReasons } from '../outsidePurchase'

type HistoryItem = ReleasePackageSummary | { id: string; number: string; state: string; description: string }
defineProps<{ records: HistoryItem[]; selected: string; outside: boolean; canCreate: boolean; busy: boolean }>()
defineEmits<{ select: [id: string] }>()
function description(item: HistoryItem) {
  if ('description' in item) return item.description
  if (item.scope === 'PlannedOutsidePurchase') return outsideReasons[item.plannedOutsidePurchase?.reasonCode ?? ''] || '计划外购买'
  if (item.scope === 'Nameplate') return '铭牌'
  if (item.scope === 'LegacyCombined') return '历史组合'
  if (item.scope.endsWith('LongLead')) return '长交期'
  if (item.scope.endsWith('Supplement')) return '增补/变更'
  return '正式发布'
}
</script>

<template>
  <div class="release-records" role="region" aria-label="发布包记录">
    <header><strong>{{ outside ? '购买记录' : '发布记录' }}</strong>
      <button v-if="canCreate && selected" type="button" class="pdm-text-action" :disabled="busy" @click="$emit('select','')">{{ outside ? '新建购买' : '＋ 新建发布' }}</button>
    </header>
    <button v-for="item in records" :key="item.id" class="release-record" type="button" :disabled="busy"
      :aria-current="item.id === selected" :class="{ 'is-active': item.id === selected }" @click="$emit('select',item.id)">
      <strong :title="item.number">{{ item.number }}</strong>
      <small :title="description(item)">{{ description(item) }}</small>
      <span :class="{ 'is-success': item.state==='已发布', 'is-danger-state':['已退回','发布失败'].includes(item.state) }">{{ item.state }}</span>
    </button>
    <p v-if="!records.length" class="pdm-muted">暂无记录</p>
  </div>
</template>

<style scoped>
.release-records header { position:sticky;top:-12px;background:var(--pdm-surface);padding-block:6px;z-index:1; }
.release-records .release-record {
  box-sizing: border-box; display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, max-content) auto;
  width: 100%; height: 40px; align-items: center; gap: 6px; padding: 0 8px;
  border: none; border-radius: 8px; background: transparent; color: var(--pdm-text);
  font-size: var(--pdm-font-size-body); text-align: left; cursor: pointer; white-space: nowrap;
}
.release-record :is(strong, small) { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
.release-record strong { font-weight: 550; }
.release-record small { max-width: 7em; }
.release-record small,.release-record span {font-size:var(--pdm-font-size-caption);color:var(--pdm-muted)}
.release-record span {color:var(--pdm-blue);border-radius:6px;padding:2px 6px;background:var(--pdm-blue-soft)}
.release-record span.is-success {color:var(--pdm-green);background:var(--pdm-green-soft)}
.release-record span.is-danger-state {color:var(--pdm-danger);background:var(--pdm-danger-soft)}
.release-records .release-record:hover {background:var(--pdm-surface-soft)}
.release-records .release-record.is-active {background:var(--pdm-green-soft);box-shadow:inset 3px 0 var(--pdm-green)}
</style>
