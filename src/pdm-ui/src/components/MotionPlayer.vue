<script setup lang="ts">
import { computed, defineAsyncComponent, onBeforeUnmount, ref, watch } from 'vue'
import { activeAxes, fmt, machineCheckVerdict, sampleMotion, type Axis, type MotionResult, type MotionStudy } from '../designTools/motion'
import { isDemand } from '../designTools/motionDemand'
import MotionPlot, { axisInk, motionPlots, type PlotKind } from './MotionPlot.vue'

const MotionAssembly = defineAsyncComponent(()=>import('./MotionAssembly.vue'))
const props=defineProps<{study:MotionStudy; result?:MotionResult; axis:Axis; expanded:boolean; active:boolean}>()
const emit=defineEmits<{expand:[]; select:[axis:Axis]}>()
const time=ref(0), rate=ref(1), playing=ref(false)
const kind=ref<PlotKind>('speed')
const axes=computed(()=>activeAxes(props.study))
const verdict=computed(()=>props.result&&machineCheckVerdict(props.study,props.result))
const passed=computed(()=>verdict.value==='通过'?true:verdict.value?.startsWith('未通过')?false:undefined)
const verdictHint=computed(()=>{
  if(!props.result)return ''
  const cycle='节拍 '+fmt(props.result.cycle,3)+' s'+(props.study.target?' / '+fmt(props.study.target,3)+' s':'')
  return (passed.value===true?'整机校核通过。':verdict.value==='未通过'?'有轴超出明确限值。':'')+cycle
})
const frame=computed(()=>props.result&&sampleMotion(props.result,time.value))
const stage=computed(()=>frame.value&&props.result?.stages[frame.value.stage])
const rows=computed(()=>{
  const positions=frame.value?.axes
  return positions?axes.value.map(axis=>({axis,...positions[axis]})):[]
})
let timer=0
function pause(){
  cancelAnimationFrame(timer)
  playing.value=false
}
function seek(t:number){
  pause()
  time.value=Math.max(0,Math.min(props.result?.cycle??0,t))
}
function play(){
  if(playing.value)return pause()
  const cycle=props.result?.cycle
  if(!cycle)return
  if(time.value>=cycle)time.value=0
  playing.value=true
  let last=performance.now()
  const draw=(now:number)=>{
    if(!playing.value)return
    if(now-last>=30){
      time.value=Math.min(cycle,time.value+(now-last)*rate.value/1000)
      last=now
    }
    if(time.value>=cycle)return pause()
    timer=requestAnimationFrame(draw)
  }
  timer=requestAnimationFrame(draw)
}
watch(()=>props.result,()=>seek(0))
watch(()=>props.active,on=>{if(!on)pause()})
onBeforeUnmount(pause)
defineExpose({pause,seek})
</script>
<template>
  <div class="mo-player" :class="{'mo-expanded':expanded}">
    <section class="gs-panel mo-machine">
      <div class="gs-line mo-heading">
        <div class="mo-title">
          <h3>机构仿真</h3>
          <strong v-if="verdict" class="mo-verdict" role="status" :data-gage-pass="passed" :title="verdictHint">{{isDemand(study)&&passed==null?'需求计算':verdict}}</strong>
        </div>
        <button v-for="a in axes" :key="a" type="button" class="pdm-text-action" :aria-pressed="a===axis" @click="emit('select',a)">
          <i :style="{background:axisInk[a]}"/>{{a}} 轴
        </button>
        <button v-if="!expanded" class="pdm-secondary-action" @click="emit('expand')">动态仿真</button>
      </div>
      <MotionAssembly :study="study" :result="result" :frame="frame" :axis="axis" :expanded="expanded" :active="active"
        @select="emit('select',$event)"/>
      <div v-if="result" class="gs-line mo-controls">
        <button type="button" data-pdm-primary :disabled="!result.cycle" @click="play">{{playing?'暂停':time>=result.cycle?'重播':'播放'}}</button>
        <input type="range" aria-label="仿真时间" :value="time" min="0" :max="result.cycle" step="any" @input="seek(($event.target as HTMLInputElement).valueAsNumber)">
        <output>{{time.toFixed(2)}} / {{result.cycle.toFixed(2)}} s</output>
        <el-select v-model="rate" aria-label="播放倍速">
          <el-option v-for="speed in [.1,.25,.5,1,2,5]" :key="speed" :value="speed" :label="speed+' ×'"/>
        </el-select>
      </div>
      <small v-else>当前显示机构预览，完成运动参数后可播放。</small>
      <div v-if="stage" class="gs-line mo-step">
        <b>{{stage?.name}}</b>
        <small>{{stage?.loaded?'带载':'空载'}} · {{fmt(study.tool+(stage?.loaded?study.payload:0))}} kg（含夹具）</small>
      </div>
      <div v-if="expanded&&result" class="gs-scroll mo-live">
        <table aria-label="各轴实时运动参数" data-pdm-min-width="430">
          <thead><tr><th>轴</th><th>位移 mm</th><th>速度 mm/s</th><th>扭矩 N·m</th><th>转速 rpm</th><th>功率 W</th></tr></thead>
          <tbody>
            <tr v-for="row in rows" :key="row.axis" :class="{current:row.axis===axis}">
              <td><button class="pdm-text-action" :aria-label="'查看 '+row.axis+' 轴'" @click="emit('select',row.axis)">
                <i :style="{background:axisInk[row.axis]}"/>{{row.axis}}</button></td>
              <td>{{fmt(row.position)}}</td><td>{{fmt(row.speed)}}</td><td>{{fmt(row.torque,3)}}</td><td>{{fmt(row.rpm,0)}}</td>
              <td>{{fmt(row.power)}}</td>
            </tr>
          </tbody>
        </table>
      </div>
      <nav v-if="expanded&&result" class="gs-line mo-jumps mo-stages" aria-label="工序定位">
        <button v-for="(s,i) in result.stages" :key="i" class="pdm-text-action" :aria-pressed="i===frame?.stage" :disabled="s.end<=s.start"
          :title="fmt(s.start,3)+' ～ '+fmt(s.end,3)+' s'" @click="seek((s.start+s.end)/2)">{{i+1}} · {{s.name}}</button>
      </nav>
    </section>
    <div v-if="expanded&&result" class="gs-stack mo-charts">
      <nav class="gs-line mo-jumps" aria-label="运动曲线">
        <button v-for="(item,k) in motionPlots" :key="k" class="pdm-text-action" :aria-pressed="kind===k" @click="kind=k">{{item[0]}}</button>
      </nav>
      <MotionPlot :study="study" :result="result" :axis="axis" :kind="kind" :time="time" @seek="seek"/>
      <MotionPlot :study="study" :result="result" :axis="axis" :kind="kind==='gantt'?'position':'gantt'" :time="time" @seek="seek"/>
      <small>点击图表定位到对应时刻。转速与扭矩图按最近的工况点定位。</small>
      <slot name="summary"/>
    </div>
  </div>
</template>
<style scoped>
.mo-player{display:grid;grid-template-columns:minmax(0,1fr);align-items:start;min-width:0;gap:10px;font-variant-numeric:tabular-nums}
.mo-player :is(.mo-heading,.mo-jumps){gap:4px}
.mo-title{display:flex;align-items:center;gap:8px;margin-inline-end:auto}
.mo-verdict{padding:2px 8px;border-radius:999px;white-space:nowrap}
.mo-verdict[data-gage-pass='true']{background:var(--pdm-green-soft)}
.mo-verdict[data-gage-pass='false']{background:var(--pdm-danger-soft)}
.mo-player .pdm-text-action{width:auto;min-width:0;padding:0 8px;white-space:nowrap}
.mo-player .pdm-text-action[aria-pressed=true],.mo-player .current{color:var(--pdm-theme-accent);background:color-mix(in srgb,var(--pdm-theme-accent) 8%,var(--pdm-surface));font-weight:600}
.mo-player i{display:inline-block;width:8px;height:8px;border-radius:2px;margin-inline-end:5px}
.mo-player .mo-controls input[type=range]{flex:1;min-width:68px;accent-color:var(--pdm-theme-accent);height:22px;padding:0;border:0;background:transparent}
.mo-controls input::-webkit-slider-runnable-track{height:6px;border-radius:999px;background:var(--pdm-container-border,var(--pdm-border))}
.mo-controls input::-webkit-slider-thumb{margin-top:-5px}
.mo-controls output{min-width:96px;text-align:center}
.mo-controls .el-select{width:82px}
.mo-player .mo-step{justify-content:space-between}
.mo-player .mo-live th:first-child{width:50px}
.mo-player .mo-live table{min-width:430px}
.mo-player .mo-live td{padding-block:2px}
.mo-stages{flex-wrap:nowrap;overflow:auto;scrollbar-width:thin}
.mo-charts .mo-jumps button{flex:auto}
.mo-charts :deep(.mo-plot svg){max-height:clamp(130px,16vh,200px)}
@container(min-width:1080px){.mo-player.mo-expanded{grid-template-columns:minmax(0,1.25fr) minmax(440px,1fr)}}
</style>
