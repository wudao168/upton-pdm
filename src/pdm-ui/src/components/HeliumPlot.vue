<script setup lang="ts">
import { computed } from 'vue'
import { sampleAt, type HeliumResult, type HeliumSample } from '../designTools/helium'
import { format, pressureFactor, leakFactor, type Plan } from '../designTools/heliumDisplay'

const props=defineProps<{study:Plan; result:HeliumResult; time:number; kind:number; printing?:boolean}>()
const emit=defineEmits<{seek:[number]}>()
const gantt=computed(()=>props.kind===5)
const ganttBottom=computed(()=>12+23*props.result.stages.length)
const paint=computed(()=>props.printing?['#00856a','#365eb5','#af5d00']:['var(--pdm-theme-accent)','var(--pdm-blue, #517dcc)','var(--pdm-orange)'])
const chart=computed(()=>{
  const {study:s,result:r,kind:k}=props
  const pressure=pressureFactor(s), leak=leakFactor(s), speed=k===2, log=k===0||k===3
  type Trace={title:string; value:(f:HeliumSample)=>number}
  const series:Trace[][]=[
    [{title:'箱体绝压',value:f=>f.pressure*pressure},{title:'目标',value:()=>+s.targetPressure*pressure}],
    [{title:'工件绝压',value:f=>f.partPressure*pressure}],
    [{title:'箱口',value:f=>f.speed},{title:'泵组',value:f=>f.pumpSpeed}],
    [{title:'仪器读数',value:f=>(f.signal+f.background)*leak},{title:'本底',value:f=>f.background*leak},
      {title:'上限对应读数',value:f=>(f.background+f.thresholdSignal)*leak}],
    [{title:'工件氦浓度',value:f=>f.heliumPercent}],
  ]
  const traces=series[k]??[]
  const unit=[s.pressureUnit,s.pressureUnit,'L/s',s.leakUnit,'%', 's'][k]
  // 清扫时主泵重新接入，箱压可上升，抽速曲线仍按压力从高到低排列。
  const points=speed?r.samples.filter(f=>f.main && f.stage!==1).sort((a,b)=>b.pressure-a.pressure):r.samples
  const xVal=(f:HeliumSample)=>speed?Math.log10(Math.max(f.pressure*pressure,1e-16)):f.time
  const minX=speed&&points.length?xVal(points[points.length-1]):0
  const maxX=speed?Math.max(minX+.01,xVal(points[0]??r.samples[0])):Math.max(.001,r.cycle)
  const left=gantt.value?112:71, span=543-left
  const x=(n:number)=>left+span*(n-minX)/(maxX-minX)
  const ticks=Array.from({length:5},(_,i)=>i/4)
  let min=Infinity,max=0
  for(const trace of traces)for(const f of points){
    const v=trace.value(f)
    if(Number.isFinite(v)&&v>0){min=Math.min(min,v);max=Math.max(max,v)}
  }
  const lo=log?Math.floor(Math.log10(Math.min(min,max||1))):0
  const hi=log?Math.max(lo+1,Math.ceil(Math.log10(max||1))):k===4?100:max*1.06||1
  const step=Math.max(1,Math.ceil((hi-lo)/6))
  const yTicks=log?Array.from({length:Math.floor((hi-lo)/step)+1},(_,i)=>i*step/(hi-lo)):ticks
  const y=(v:number)=>164-145*(Math.max(lo,log?(v>0?Math.log10(v):lo):v)-lo)/(hi-lo)
  const plot=traces.map(trace=>({...trace,points:points.map(f=>x(xVal(f)).toFixed(2)+','+y(trace.value(f)).toFixed(2)).join(' ')}))
  return {plot,x,y,xVal,left,unit,
    xTicks:ticks.map(t=>({x:left+span*t,label:format(speed?10**(minX+t*(maxX-minX)):t*maxX,1)})),
    yTicks:yTicks.map(t=>({y:164-145*t,label:format(log?10**(lo+t*(hi-lo)):t*hi,2)})),
    label:speed?'箱体绝压 / '+s.pressureUnit+'（对数）':'时间 / s'}
})
const current=computed(()=>sampleAt(props.result,props.time))
const cursor=computed(()=>chart.value.x(chart.value.xVal(current.value)))
function seek(e:MouseEvent){
  if(props.printing||props.kind===2)return
  const bounds=(e.currentTarget as SVGSVGElement).getBoundingClientRect()
  emit('seek',props.result.cycle*Math.min(1,Math.max(0,((e.clientX-bounds.left)*620/bounds.width-chart.value.left)/(543-chart.value.left))))
}
</script>
<template>
  <section class="gs-panel he-plot">
    <div class="gs-line">
      <h3>{{['箱体压力','工件压力','抽速与压力','漏率响应','氦气浓度','工艺甘特图'][kind]}} · {{chart.unit}}{{kind===0||kind===3?'（对数）':''}}</h3>
      <small v-for="(line,i) in chart.plot" :key="line.title">{{i===0?'━':i===1?'┄':'┈'}} {{line.title}}
        <b v-if="!printing && (kind!==2||current.main)">{{format(line.value(current))}}</b>
      </small>
    </div>
    <svg :viewBox="'0 0 620 '+(gantt?ganttBottom+40:205)" width="100%" role="img" :aria-label="gantt?'各工序起止时间':'仿真曲线'" @click="seek">
      <g font-size="13" fill="currentColor">
        <g v-for="(tick,i) in chart.xTicks" :key="i">
          <line :x1="tick.x" :x2="tick.x" y1="16" :y2="gantt?ganttBottom:164" stroke="currentColor" opacity=".15"/>
          <text :x="tick.x" :y="gantt?ganttBottom+17:181" text-anchor="middle">{{tick.label}}</text>
        </g>
        <text x="320" :y="gantt?ganttBottom+36:201" text-anchor="middle">{{chart.label}}</text>
        <template v-if="gantt">
          <g v-for="(st,i) in result.stages" :key="i">
            <text x="105" :y="25+23*i" text-anchor="end" font-size="12">{{st.name}}</text>
            <line x1="112" x2="543" :y1="21+i*23" :y2="21+i*23" stroke="currentColor" stroke-width="13" opacity=".045"/>
            <rect v-if="st.duration>0" :x="chart.x(st.start)" :width="Math.max(1,chart.x(st.end)-chart.x(st.start))" :y="14+i*23" height="14" rx="2" :fill="paint[i===1||i===10?1:i===6||i===8?2:0]"/>
            <text x="611" :y="25+23*i" text-anchor="end">{{format(st.duration)}} s</text>
          </g>
        </template>
        <template v-else>
          <g v-for="(tick,i) in chart.yTicks" :key="i">
            <line x1="71" x2="543" :y1="tick.y" :y2="tick.y" stroke="currentColor" opacity=".14"/>
            <text x="64" :y="tick.y+4" text-anchor="end">{{tick.label}}</text>
          </g>
          <polyline v-for="(line,i) in chart.plot" :key="line.title" :points="line.points" fill="none" :stroke="paint[i]" :stroke-width="i?1.7:2.5" :stroke-dasharray="i===0?undefined:i===1?'7 4':'3 3'"/>
        </template>
        <g v-if="!printing && (kind!==2||current.main)">
          <line :x1="cursor" :x2="cursor" y1="12" :y2="gantt?ganttBottom:164" stroke="currentColor" opacity=".6" stroke-dasharray="3 3"/>
          <circle v-if="chart.plot.length" :cx="cursor" :cy="chart.y(chart.plot[0].value(current))" r="4" :fill="paint[0]"/>
        </g>
      </g>
    </svg>
  </section>
</template>
<style scoped>
.he-plot svg{max-height:290px;cursor:crosshair;display:block}
.he-plot small b{color:var(--pdm-text);font-variant-numeric:tabular-nums}
</style>
