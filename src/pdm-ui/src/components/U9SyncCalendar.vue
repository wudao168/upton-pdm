<script setup lang="ts">
export interface SyncCalendar {
  mode: 'Interval' | 'Daily' | 'Weekly' | 'Monthly' | 'Manual'
  every: number
  weekday: number
  monthDay: number
  at: string
}
const value = defineModel<SyncCalendar>({ required: true })
defineProps<{ label: string }>()
const modes = [
  { value: 'Interval', label: '按间隔' }, { value: 'Daily', label: '按天' },
  { value: 'Weekly', label: '按周' }, { value: 'Monthly', label: '按月' }, { value: 'Manual', label: '仅手动' },
]
const days = ['星期日', '星期一', '星期二', '星期三', '星期四', '星期五', '星期六']
function change(mode: SyncCalendar['mode']) {
  value.value = { ...value.value, mode, every: mode === 'Interval' ? 60 : 1 }
}
</script>

<template>
  <fieldset class="sync-calendar">
    <legend>{{ label }}</legend>
    <el-select :model-value="value.mode" :aria-label="label + '的频率'" @change="change">
      <el-option v-for="mode in modes" :key="mode.value" v-bind="mode" />
    </el-select>
    <template v-if="value.mode !== 'Manual'">
      <label>间隔（{{ { Interval: '分钟', Daily: '天', Weekly: '周', Monthly: '月' }[value.mode] }}）
        <el-input-number v-model="value.every" :min="1" :precision="0"
          :max="{ Interval: 525600, Daily: 366, Weekly: 52, Monthly: 24 }[value.mode]" />
      </label>
      <label v-if="value.mode === 'Weekly'">星期
        <el-select v-model="value.weekday" :aria-label="label + '的星期'">
          <el-option v-for="(day, index) in days" :key="day" :label="day" :value="index" />
        </el-select>
      </label>
      <label v-if="value.mode === 'Monthly'">每月日期
        <el-input-number v-model="value.monthDay" :min="1" :max="31" :precision="0" />
      </label>
      <label v-if="value.mode !== 'Interval'">北京时间
        <el-time-picker :model-value="value.at" format="HH:mm" value-format="HH:mm:ss" :clearable="false"
          :aria-label="label + '的执行时间'" @update:model-value="value.at = String($event)" />
      </label>
    </template>
  </fieldset>
</template>

<style scoped>
.sync-calendar{display:flex;align-items:end;flex-wrap:wrap;gap:8px;border:1px solid var(--pdm-container-border,var(--pdm-border));padding:8px;margin:0}
.sync-calendar :deep(.el-select){width:120px}
.sync-calendar label{display:grid;gap:4px}
</style>
