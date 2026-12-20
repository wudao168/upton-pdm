<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { fmt, type Axis, type MotionStudy } from '../designTools/motion'
import type { AxisControl } from '../designTools/motionVerification'
import type { MotionAdvice } from '../designTools/motionAdvice'
import { fullStrokeTime, motionFromTime } from '../designTools/motionTime'

const props = defineProps<{ study: MotionStudy; axis: Axis; control: AxisControl; advice?: MotionAdvice }>()
const current = computed(() => props.study.axes[props.axis])
const fields = [['accel','加速度 m/s²'],['decel','减速度 m/s²']] as const
const actual = computed(() => fullStrokeTime(current.value, props.study.profile))
type Input = number | ''
const total = ref<Input>()
const rise = ref<Input>()
const fall = ref<Input>()
const divisions = ref<2 | 3>(3)
const duration = computed(() => Number(total.value ?? actual.value))
const phase = computed(() => duration.value / divisions.value)
const preview = computed(() => motionFromTime(current.value.stroke, props.study.profile, duration.value,
  Number(rise.value ?? phase.value), Number(fall.value ?? phase.value)))

function divide(parts: 2 | 3) {
  divisions.value = parts
  rise.value = fall.value = undefined
}
watch([() => props.study, () => props.axis, current], () => {
  total.value = undefined
  divide(3)
})

// 展示自动值时截短小数，预览和应用保留完整精度。
const display = (n?: number) => n && Number.isFinite(n) ? Number(n.toPrecision(8)) : ''
const input = (event: Event): Input => {
  const value = (event.target as HTMLInputElement).valueAsNumber
  return Number.isFinite(value) ? value : ''
}
function updateSpeed(event:Event){
  const value=input(event)
  props.control.autoSpeed=value===''
  props.control.autoAccel=true
  if(value!=='')current.value.speed=value
}
function updateTime(event:Event){
  const value=input(event)
  props.control.time=value===''?null:value
  if(value!=='')props.control.autoAccel=true
}
function apply() {
  const values = preview.value.values
  if (!values) return
  Object.assign(props.control,{autoSpeed:false,autoAccel:false,time:null})
  Object.assign(current.value, values)
}
</script>

<template>
  <div class="gs-fields ms-settings">
    <label>目标单程时间 s
      <input type="number" min="0" max="86400" step="any" aria-label="目标单程时间 s" :value="control.time"
        placeholder="选填"
        @input="updateTime">
    </label>
    <label>速度上限 mm/s
      <input type="number" min="0" step="any" aria-label="速度上限 mm/s"
        :value="control.autoSpeed?'':display(current.speed)"
        :placeholder="advice?.values?'自动 '+fmt(advice.values.speed,3):'自动'" @input="updateSpeed">
    </label>
  </div>
  <small v-if="advice?.time">预计全行程单程 {{fmt(advice.time,3)}} s · 加减速度 {{fmt(current.accel,3)}} / {{fmt(current.decel,3)}} m/s²</small>
  <div class="ms-time-options">
  <details class="ms-time">
    <summary>按加减速时间试算</summary>
    <div class="gs-fields">
      <label>单程时间 s
        <input type="number" step="any" min="0" max="86400" aria-label="单程时间 s"
          :value="total ?? display(actual)" @input="total = input($event)">
      </label>
      <div class="gs-line">
        <button type="button" class="pdm-secondary-action" @click="divide(3)">三段等时</button>
        <button type="button" class="pdm-secondary-action" @click="divide(2)">无匀速段</button>
      </div>
      <label>加速时间 s
        <input type="number" step="any" min="0" aria-label="加速时间 s"
          :value="rise ?? display(phase)" @input="rise = input($event)">
      </label>
      <label>减速时间 s
        <input type="number" step="any" min="0" aria-label="减速时间 s"
          :value="fall ?? display(phase)" @input="fall = input($event)">
      </label>
    </div>
    <div class="gs-line ms-time-result">
      <div role="status">
        <template v-if="preview.values">
          <b>{{ axis }} 轴 · {{ fmt(preview.values.speed, 4) }} mm/s</b>
          {{ preview.flat ? '匀速 ' + fmt(preview.flat, 4) + ' s' : '无匀速段' }}
          <br>加速度 {{ fmt(preview.values.accel, 4) }} m/s² · 减速度 {{ fmt(preview.values.decel, 4) }} m/s²
        </template>
        <span v-else>{{ preview.error }}</span>
      </div>
      <button type="button" data-pdm-primary :disabled="!preview.values" @click="apply">应用到本轴</button>
    </div>
    <small>按本轴全行程从静止到停止计算，不含停留和等候时间。应用后本轴改用手动速度和加减速度。</small>
  </details>
  <details class="ms-time">
    <summary>速度与加减速计算依据</summary>
    <div class="gs-line ms-switches">
      <label><input type="checkbox" aria-label="自动速度" v-model="control.autoSpeed">自动速度</label>
      <label><input type="checkbox" aria-label="自动加减速" v-model="control.autoAccel">自动加减速</label>
    </div>
    <div class="gs-fields ms-settings">
      <label v-for="[key,label] in fields" :key="axis+key">{{label}}
        <input type="number" min="0" step="any" :aria-label="label" :readonly="control.autoAccel"
          :value="display(current[key])" @input="current[key]=($event.target as HTMLInputElement).valueAsNumber">
      </label>
      <label v-if="control.autoSpeed&&control.time==null&&current.motor.params.ratedRpm==null">参考转速 rpm
        <input type="number" min="0" step="any" aria-label="参考转速 rpm" v-model.number="control.referenceRpm">
      </label>
    </div>
    <small v-if="advice?.note" class="ms-info">{{advice.note}}单程按全行程计算，不含等待。</small>
  </details>
  </div>
</template>

<style scoped>
.ms-switches{gap:14px;flex-wrap:wrap}
.ms-time-options{display:flex;flex-wrap:wrap;gap:2px 14px;min-width:0}
.ms-time-options>details[open]{flex-basis:100%}
.ms-settings input[readonly]{color:var(--pdm-theme-accent)!important;font-weight:600!important;background:color-mix(in srgb,var(--pdm-theme-accent) 5%,var(--pdm-surface))!important}
.ms-info{line-height:1.55}
.ms-time-result{margin:8px 0 4px;justify-content:space-between}
.ms-time-result b{color:var(--pdm-theme-accent);margin-inline-end:8px}
.ms-time-result span{color:var(--pdm-danger)}
</style>
