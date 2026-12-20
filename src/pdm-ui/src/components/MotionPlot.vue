<script lang="ts">
export const motionPlots = {
  position: ['位移', 'mm'], speed: ['速度', 'mm/s'], accel: ['加速度', 'm/s²'],
  torque: ['扭矩', 'N·m'], rpm: ['电机转速', 'rpm'], power: ['功率', 'W'],
  envelope: ['转速与扭矩', 'N·m'], gantt: ['工艺甘特图', 's'],
} as const
export type PlotKind = keyof typeof motionPlots
// 与机构的 X、Y、Z 三色一致。部分主题的强调色和 --pdm-blue 同色，不宜用作不同轴。
export const axisInk = {
  X: '#0ba58b', Y: '#397fd1', Z: '#d97b26',
}
</script>

<script setup lang="ts">
import { isDemand } from '../designTools/motionDemand'
import { computed } from 'vue'
import { fmt, sampleMotion, type Axis, type MotionResult, type MotionStudy } from '../designTools/motion'

const props = withDefaults(defineProps<{
  study: MotionStudy; result: MotionResult; axis?: Axis; kind: PlotKind; time?: number; printing?: boolean
}>(), { time:0 })
const emit = defineEmits<{ seek:[time:number] }>()
const current = computed(() => sampleMotion(props.result, props.time))
const active = computed(() => props.axis ?? props.result.axes[0])
const colors = computed(() => props.printing ? {X:'#008268', Y:'#305faf', Z:'#b05809'} : axisInk)
const pattern = { X:'', Y:'7 3', Z:'3 3' }
const width = 600, left = 72, right = 570, top = 15, bottom = 174
const ticks = [0, .25, .5, .75, 1]
function label(n:number) {
  const a=Math.abs(n)
  return a > 1e5 || a>0 && a<0.001 ? n.toExponential(1) : fmt(n, a<1 ? 3 : 2)
}
const chart = computed(() => {
  const { result:r, kind:k } = props
  const scatter = k==='envelope'
  const axes = scatter ? [active.value] : r.axes
  const motor = r.byAxis[active.value].motor.params
  type Reading=(typeof r.samples)[number]
  const abscissa = (f:Reading) => scatter ? Math.abs(f.axes[active.value].rpm) : f.time
  const value = (f:Reading,a:Axis) => k==='gantt' ? 0 : k==='envelope' ? Math.abs(f.axes[a].torque) : f.axes[a][k]
  let hi=0, lo=0, maxX=scatter ? 0 : r.cycle
  const refs = scatter ? [
    {title:'额定扭矩',value:motor.rated,vertical:false},
    {title:'峰值扭矩',value:motor.peak,vertical:false},
    {title:isDemand(props.study)?'参考转速':'额定转速',value:motor.ratedRpm,vertical:true},
    {title:'最高转速',value:motor.rpm,vertical:true},
  ].filter((v):v is {title:string;value:number;vertical:boolean} => typeof v.value==='number' && v.value>0) : []
  for(const ref of refs) {
    if(ref.vertical) maxX=Math.max(maxX,ref.value)
    else hi=Math.max(hi,ref.value)
  }
  if(k!=='gantt') for(const sample of r.samples){
    if(scatter) maxX=Math.max(maxX,abscissa(sample))
    for(const axis of axes){
      const v=value(sample,axis)
      hi=Math.max(hi,v)
      lo=Math.min(lo,v)
    }
  }
  if(scatter) maxX*=1.04
  if(maxX<=0)maxX=1
  if(lo===hi)hi=1
  // 同一时间轴只缩放一次，播放时仅更新游标和各轴当前值。
  const x=(t:number)=>left+(right-left)*t/maxX
  const y=(v:number)=>bottom-(bottom-top)*(v-lo)/(hi-lo)
  const traces = k==='gantt' ? [] : axes.map(axis=>{
    const points = r.samples.map(f=>x(abscissa(f)).toFixed(2)+','+y(value(f,axis)).toFixed(2))
    return { axis, points:points.join(' '),
      // 工况点去重后合并为一条路径，避免给每个采样点创建 DOM 元素。
      dots:scatter?Array.from(new Set(points),p=>'M'+p+'h.01').join('') : '' }
  })
  return {
    x,y,abscissa,value,traces,refs,zero:y(0),scatter,
    xt:ticks.map(p=>({x:x(p*maxX),label:label(p*maxX)})),
    yt:ticks.map(p=>({y:y(lo+p*(hi-lo)),label:label(lo+p*(hi-lo))})),
  }
})
const cursor = computed(()=>chart.value.x(chart.value.abscissa(current.value)))
const gantt = computed(()=>{
  const r=props.result, x=chart.value.x
  const lanes = r.axes.map((a,i)=>({name:a+' 轴',axis:a,y:57+30*i}))
  const stages = r.stages.map((s,i)=>({
    ...s, i, x:x(s.start), w:x(s.end)-x(s.start),
    label:s.name+'　'+fmt(s.start,3)+' ～ '+fmt(s.end,3)+' s'+(s.wait?'，停留 '+fmt(s.wait,3)+' s':''),
    runs:lanes.filter(l=>s.ramps[l.axis].duration>0).map(l=>({...l,w:x(s.start+s.ramps[l.axis].duration)-x(s.start)})),
  }))
  return {lanes, stages, load:57+30*lanes.length}
})
function seek(e:MouseEvent){
  if(props.printing)return
  const svg=e.currentTarget as SVGSVGElement
  const matrix=svg.getScreenCTM()
  if(!matrix)return
  const point=new DOMPoint(e.clientX,e.clientY).matrixTransform(matrix.inverse())
  const c=chart.value
  if(c.scatter){
    let nearest=Infinity,time=0
    for(const f of props.result.samples){
      const d=(c.x(c.abscissa(f))-point.x)**2+(c.y(c.value(f,active.value))-point.y)**2
      if(d<nearest){nearest=d;time=f.time}
    }
    emit('seek',time)
  }else emit('seek',props.result.cycle*Math.max(0,Math.min(1,(point.x-left)/(right-left))))
}
</script>
<template>
  <section class="gs-panel mo-plot">
    <div class="gs-line">
      <h3>{{chart.scatter?active+' 轴 · ':''}}{{ motionPlots[kind][0] }} · {{ motionPlots[kind][1] }}</h3>
      <small v-for="trace in chart.traces" :key="trace.axis">
        <b :style="{color:colors[trace.axis]}">{{trace.axis==='X'?'━':trace.axis==='Y'?'┄':'┈'}} {{trace.axis}}</b>
        <template v-if="!printing"> {{fmt(chart.value(current,trace.axis),3)}}</template>
      </small>
    </div>
    <svg :viewBox="'0 0 '+width+' 218'" role="img" :aria-label="motionPlots[kind][0]" :class="{interactive:!printing}" @click="seek">
      <g fill="currentColor" font-size="13">
        <g v-for="tick in chart.xt" :key="tick.x">
          <line :x1="tick.x" :x2="tick.x" :y1="top" :y2="bottom" stroke="currentColor" opacity=".11"/>
          <text :x="tick.x" y="192" text-anchor="middle">{{tick.label}}</text>
        </g>
        <text :x="(right+left)/2" y="213" text-anchor="middle">{{chart.scatter?'电机转速 / rpm':'时间 / s'}}</text>
        <template v-if="kind==='gantt'">
          <text x="60" y="28" text-anchor="end">工序</text>
          <g v-for="lane in gantt.lanes" :key="lane.axis">
            <text x="60" :y="lane.y+4" text-anchor="end">{{lane.name}}</text>
            <path :d="'M'+left+' '+lane.y+'H'+right" stroke="currentColor" stroke-width="17" opacity=".05"/>
          </g>
          <text x="60" :y="gantt.load+4" text-anchor="end">带载</text>
          <path :d="'M'+left+' '+gantt.load+'H'+right" stroke="currentColor" stroke-width="17" opacity=".05"/>
          <g v-for="s in gantt.stages" :key="s.i">
            <title>{{s.label}}</title>
            <rect :x="s.x" :y="top" :width="Math.max(0,s.w-.8)" :height="bottom-top" fill="currentColor"
              :opacity="!printing && current.stage===s.i ? .11 : s.i%2 ? .035 : 0"/>
            <text v-if="s.w>17" :x="s.x+s.w/2" y="28" text-anchor="middle">{{s.w>s.name.length*14+5?s.name:s.i+1}}</text>
            <rect v-for="lane in s.runs" :key="lane.axis" :x="s.x" :y="lane.y-8" :width="Math.max(.6,lane.w-1)" height="16" rx="2" :fill="colors[lane.axis]">
              <title>{{lane.axis}} 轴 · {{fmt(s.ramps[lane.axis].duration,3)}} s</title>
            </rect>
            <rect v-if="s.w>0 && s.loaded" :x="s.x" :y="gantt.load-8" :width="Math.max(.6,s.w-1)" height="16" rx="2" fill="currentColor" opacity=".52"/>
          </g>
        </template>
        <template v-else>
          <g v-for="tick in chart.yt" :key="tick.y">
            <line :x1="left" :x2="right" :y1="tick.y" :y2="tick.y" stroke="currentColor" opacity=".12"/>
            <text x="65" :y="tick.y+4" text-anchor="end">{{tick.label}}</text>
          </g>
          <line :x1="left" :x2="right" :y1="chart.zero" :y2="chart.zero" stroke="currentColor" opacity=".36"/>
          <line v-for="ref in chart.refs" :key="ref.title" :x1="ref.vertical?chart.x(ref.value):left" :x2="ref.vertical?chart.x(ref.value):right"
            :y1="ref.vertical?top:chart.y(ref.value)" :y2="ref.vertical?bottom:chart.y(ref.value)"
            :stroke="ref.title.includes('额定')?colors.Y:colors.Z" stroke-dasharray="5 3"/>
          <template v-for="line in chart.traces" :key="line.axis">
            <path v-if="chart.scatter" :d="line.dots" :stroke="colors[line.axis]" stroke-linecap="round" stroke-width="4.5" fill="none"/>
            <polyline v-else :points="line.points" :stroke="colors[line.axis]" :stroke-dasharray="pattern[line.axis]"
              :stroke-width="!printing && active===line.axis?3:2" stroke-linejoin="round" fill="none"/>
            <circle v-if="!printing" :cx="cursor" :cy="chart.y(chart.value(current,line.axis))" r="4.5" stroke="currentColor" :fill="colors[line.axis]"/>
          </template>
        </template>
        <line v-if="!printing" :x1="cursor" :x2="cursor" :y1="top-3" :y2="bottom" stroke="currentColor" opacity=".65" stroke-dasharray="4 3"/>
      </g>
    </svg>
    <div v-if="chart.scatter" class="mo-limits">
      <small v-for="ref in chart.refs" :key="ref.title">
        <b :style="{color:ref.title.includes('额定')?colors.Y:colors.Z}">┄</b> {{ref.title}} {{fmt(ref.value,3)}} {{ref.vertical?'rpm':'N·m'}}
      </small>
      <small>工况点取绝对值。虚线为电机参数参考，转速对应的可用扭矩需查厂家曲线。</small>
    </div>
  </section>
</template>
<style scoped>
.mo-plot svg{display:block;width:100%;max-height:305px}
.mo-plot .interactive{cursor:crosshair}
.mo-plot small{color:inherit;white-space:nowrap}
.mo-plot .mo-limits{display:flex;flex-wrap:wrap;gap:4px 10px}
.mo-plot .mo-limits small{white-space:normal}
</style>
