<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { sampleAt } from '../designTools/helium'
import { format, leakFactor, pressureFactor, type Snapshot } from '../designTools/heliumDisplay'
import HeliumScene from './HeliumScene.vue'
import HeliumPlot from './HeliumPlot.vue'

const props=defineProps<Snapshot & {expanded:boolean; active:boolean}>()
defineEmits<{expand:[]}>()
const time=ref(0),rate=ref(1),playing=ref(false),three=ref(false),kind=ref(0)
const now=computed(()=>sampleAt(props.result,time.value))
const names=['箱体压力','工件压力','泵组抽速','漏率响应','氦气浓度','工艺甘特图']
const cards=computed(()=>{
  const r=props.result,s=props.study
  return [
    ['箱体抽空',r.reached?format(r.pumpTime):'未达到',r.reached?'s':'','有效容积 '+format(r.freeVolume)+' L'],
    ['响应 T95',r.compatible?format(r.t95):'待复核',r.compatible?'s':'','检测窗口 '+s.measureTime+' s'],
    ['整机节拍',r.compatible?format(r.cycle):'待复核',r.compatible?'s':'','目标 '+s.targetCycle+' s · '+r.verdict],
  ]
})
const live=computed(()=>{
  const s=props.study,f=now.value
  const p=(v:number)=>format(v*pressureFactor(s))+' '+s.pressureUnit
  return [['箱体绝压',p(f.pressure)],['工件绝压',p(f.partPressure)],['入口绝压',f.detector?p(f.inletPressure):'隔离'],
    ['前级绝压',p(f.forePressure)],['净氦信号',f.detector?format(f.signal*leakFactor(s))+' '+s.leakUnit:'未接入']]
})
let timer=0
function pause(){cancelAnimationFrame(timer);playing.value=false}
function seek(t:number){
  pause()
  time.value=Math.max(0,Math.min(t,props.result.cycle))
}
function play(){
  if(playing.value)return pause()
  if(!props.active)return
  if(time.value>=props.result.cycle)time.value=0
  playing.value=true
  let previous=performance.now()
  const draw=(at:number)=>{
    if(!playing.value)return
    if(at-previous>=30){
      time.value=Math.min(props.result.cycle,time.value+(at-previous)*rate.value/1000)
      previous=at
    }
    if(time.value>=props.result.cycle)pause()
    else timer=requestAnimationFrame(draw)
  }
  timer=requestAnimationFrame(draw)
}
watch(()=>props.active,v=>{if(!v)pause()})
watch(()=>props.result,()=>seek(time.value))
onBeforeUnmount(pause)
defineExpose({pause,seek})
</script>
<template>
  <div class="gs-stack he-player" :class="{'he-wide':expanded}">
    <div class="gs-entry he-cards">
      <div class="gs-metrics">
        <article class="pdm-stat-card" v-for="[title,value,unit,desc] in cards" :key="title">
          <span>{{title}}</span><strong>{{value}} <small>{{unit}}</small></strong><small>{{desc}}</small>
        </article>
      </div>
    </div>
    <div v-if="result.warnings.length" class="he-warn" role="status">
      <p v-for="w in result.warnings" :key="w">{{w}}</p>
    </div>
    <div class="he-views">
      <section class="gs-panel he-stage">
        <div class="gs-line"><h3>{{result.stages[now.stage]?.name}} {{now.partVacuum&&now.main?' · 工件预抽中':now.venting&&now.partVenting?' · 工件复压':''}}</h3>
          <button v-if="!expanded" class="pdm-secondary-action" @click="$emit('expand')">动态仿真</button>
          <button class="pdm-secondary-action" :aria-pressed="!three" @click="three=false">二维气路</button>
          <button class="pdm-secondary-action" :aria-pressed="three" @click="three=true">三维装配</button>
        </div>
        <HeliumScene :study="study" :result="result" :time="time" :three="three" :active="active"/>
        <div class="gs-line he-controls">
          <button data-pdm-primary @click="play">{{playing?'暂停':time>=result.cycle?'重播':'播放'}}</button>
          <input type="range" aria-label="仿真时间" :value="time" min="0" :max="result.cycle" step="any" @input="seek(($event.target as HTMLInputElement).valueAsNumber)">
          <output>{{time.toFixed(2)}} / {{result.cycle.toFixed(2)}} s</output>
          <el-select v-model="rate" aria-label="播放倍速"><el-option v-for="n in [.25,.5,1,2,5,10]" :key="n" :label="n+' ×'" :value="n"/></el-select>
        </div>
        <div class="he-live"><div v-for="[key,val] in live" :key="key"><small>{{key}}</small><b>{{val}}</b></div></div>
        <div class="gs-line he-jump">
          <button v-for="(st,i) in result.stages" :key="st.name" class="pdm-text-action" :aria-pressed="i===now.stage||i===1&&now.partVacuum||i===10&&now.partVenting" :disabled="!st.duration"
            :title="format(st.start)+' ～ '+format(st.end)+' s'" @click="seek(st.start+st.duration/2)">{{st.name}}</button>
        </div>
      </section>
      <div class="gs-stack he-charts">
        <div class="gs-line he-jump" aria-label="图表选择">
          <button v-for="(v,i) in names" :key="v" class="pdm-text-action" :aria-pressed="kind===i" @click="kind=i">{{v}}</button>
        </div>
        <HeliumPlot :result="result" :study="study" :time="time" :kind="kind" @seek="seek"/>
        <section class="gs-panel">
          <div class="gs-line"><h3>选型参考 · {{result.verdict}}</h3><small>检测能力需用标准漏孔验证</small></div>
          <div class="he-facts">
            <span>终点箱口抽速　<b>{{format(result.effectiveSpeed)}} L/s</b></span>
            <span>主抽管路损失　<b>{{format(result.lossPercent)}}%</b></span>
            <span v-if="result.compatible">仪器分流比　<b>{{format(result.split*100)}}%</b></span>
            <span v-if="result.compatible">净耗氦　<b>{{format(result.netConsumption)}} L/件</b></span>
            <span>清扫耗氮　<b>{{format(result.nitrogenLitres)}} L/箱</b></span>
            <span v-if="result.compatible">检出下限　<b>{{format(result.detectionLimit*leakFactor(study))}} {{study.leakUnit}}</b></span>
            <span v-if="result.compatible">分流补偿系数　<b>{{format(1/result.split)}} ×</b></span>
            <span>模拟漏孔　<b>{{!result.compatible?'工况需复核':+study.leak<result.detectionLimit?'低于检出下限':+study.leak>+study.limit?'超上限':'可检出 · 未超上限'}}</b></span>
          </div>
          <small v-if="result.compatible && result.split<1">并抽缩短响应时间，也会降低原始信号。分流补偿只修正分流损失，需用标准漏孔标定。</small>
          <small v-for="source in result.sources" :key="source">{{source}}</small>
        </section>
      </div>
    </div>
  </div>
</template>
<style scoped>
.he-player{gap:10px;min-width:0;font-variant-numeric:tabular-nums}
.he-player .he-cards{height:auto;display:block}
.he-cards .pdm-stat-card{min-width:0;justify-content:center}
.he-cards .gs-metrics .pdm-stat-card strong{font-size:clamp(20px,2cqw,32px)}
.he-cards .pdm-stat-card:first-child strong,.he-facts b{color:var(--pdm-theme-accent)}
.he-warn{color:var(--pdm-orange);padding:4px 10px;border-radius:8px;background:color-mix(in srgb,var(--pdm-orange) 7%,var(--pdm-surface))}
.he-views{display:grid;grid-template-columns:minmax(0,1fr);gap:10px;align-items:start}
.he-stage{gap:9px}
.he-player button[aria-pressed=true]{font-weight:600;color:var(--pdm-theme-accent);background:color-mix(in srgb,var(--pdm-theme-accent) 10%,var(--pdm-surface))}
.he-player .he-controls input[type=range]{flex:1;min-width:80px;height:22px;accent-color:var(--pdm-theme-accent);padding:0;border:none}
.he-controls input::-webkit-slider-runnable-track{height:6px;background:var(--pdm-container-border,var(--pdm-border));border-radius:999px}
.he-controls input::-webkit-slider-thumb{margin-top:-5px}
.he-controls .el-select{width:84px}
.he-controls output{min-width:105px;text-align:center}
.he-live,.he-facts{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(115px,100%),1fr));gap:6px}
.he-live div{border-left:2px solid var(--pdm-container-border,var(--pdm-border));padding-left:8px;overflow-wrap:anywhere}
.he-live b{display:block}
.he-facts{grid-template-columns:repeat(auto-fit,minmax(min(175px,100%),1fr))}
.he-jump{gap:3px}
.he-jump button{flex:auto;min-width:0;width:auto;height:27px;padding:0 6px;white-space:nowrap}
.he-charts{gap:3px}
@container(min-width:1280px){.he-wide .he-views{grid-template-columns:minmax(795px,3fr) minmax(420px,2fr)}}
@container(max-width:590px){.he-player .gs-metrics{grid-template-columns:repeat(auto-fit,minmax(145px,1fr))}}
</style>
