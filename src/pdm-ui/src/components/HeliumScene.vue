<script lang="ts">
export type PipeState = 'air' | 'he' | 'nitrogen' | 'aux' | 'off'
export type HeliumFlow = Record<'fill'|'return'|'part'|'partLink'|'partVent'|'stub'|'vent'|'purge'|'main'|'roots'|'bypass'|'test'|'fore'|'hold'|'leak', PipeState>
</script>

<script setup lang="ts">
import { computed, defineAsyncComponent, onBeforeUnmount, onMounted, ref, useId, watch } from 'vue'
import { sampleAt, type HeliumResult } from '../designTools/helium'
import { format, model, pressureFactor, type Plan } from '../designTools/heliumDisplay'

const props = defineProps<{study:Plan;result:HeliumResult;time:number;three:boolean;active:boolean}>()
const unavailable = ref(false)
const Assembly = defineAsyncComponent({
  loader: () => import('./HeliumAssembly.vue'),
  onError(_error, _retry, fail) { unavailable.value = true; fail() },
})
watch(() => props.three, () => { unavailable.value=false })
const viewport = ref<HTMLElement>()
const width = ref(830)
const id = useId()
let observer: ResizeObserver | undefined
onMounted(() => {
  observer = new ResizeObserver(([entry]) => { width.value = Math.max(748,Math.min(1060,Math.floor(entry.contentRect.width))) })
  if (viewport.value) observer.observe(viewport.value)
})
onBeforeUnmount(() => observer?.disconnect())

const frame = computed(() => sampleAt(props.result,props.time))
const parallel = computed(() => props.study.connection === '箱侧并抽')
const shared = computed(() => props.study.mainConnection==='共用主抽阀')
const ventLabels = {vent:'箱体复压',purge:'氮气清扫',partVent:'工件复压'} as const
const page = ref(0)
const pageSize = 4
const total = computed(() => props.study.pumpGroups.length)
watch(total,n=>{page.value=Math.max(0,Math.min(page.value,Math.ceil(n/pageSize)-1))})
const indices = computed(() => {
  const start=page.value*pageSize
  return Array.from({length:Math.min(pageSize,total.value-start)},(_,i)=>start+i)
})
const pitch = 96
const extra = computed(() => (indices.value.length-1)*pitch)
const rows = computed(() => indices.value.map((index,i)=>{
  const group=props.study.pumpGroups[index]
  return {index,group,boosted:group.wau!=='无',y:56-extra.value+i*pitch}
}))
const columns=[.08,.29,.56,.85]
const readings=computed(()=>rows.value.map(({index,group})=>{
  const branch=frame.value.branches[index]
  return [index+1,group.mainPipe,format(branch.pumpSpeed),format(branch.speed)]
}))
const cylindrical = computed(() => props.study.shape === '圆柱')
const gasInPart = computed(() => frame.value.heliumPercent>0)
const opening = computed(() => {
  const f=frame.value, stage=props.result.stages[f.stage]
  if(!stage || stage.duration<=0) return 0
  const progress=Math.max(0,Math.min(1,(f.time-stage.start)/stage.duration))
  return f.stage===0?1-progress:f.stage===props.result.stages.length-1?progress:0
})
// Both views use the same valve snapshot. The instrument backing pump runs even when its test port is closed.
const flow = computed<HeliumFlow>(() => {
  const f=frame.value
  const leak = gasInPart.value && (f.charging || f.detector || f.recovering) && Number(props.study.leak)>0 && Number(props.study.concentration)>0
  return {
    fill:f.charging?'he':'off', return:f.recovering?'he':'off', part:f.partVacuum?'air':'off',
    partLink:f.partVacuum || f.partVenting?'air':'off', partVent:f.partVenting?'air':'off',
    stub:f.partVacuum || f.partVenting?'air':f.charging || f.recovering?'he':'off',
    purge:f.purging?'nitrogen':'off',
    vent:f.venting?'air':'off', main:f.main?'air':'off', roots:f.roots?'air':'off', bypass:f.bypass?'air':'off',
    test:f.detector ? (leak?'he':'air') : 'off', fore:'air', hold:f.holding?'aux':'off', leak:leak?'he':'off',
  }
})
function state(key:keyof HeliumFlow,index?:number):PipeState {
  if(index===undefined || (key!=='roots' && key!=='bypass'))return flow.value[key]
  const branch=frame.value.branches[index]
  return frame.value.main && branch && branch.bypass===(key==='bypass')?'air':'off'
}
function quantity(n:string) { return +n > 1 ? ' ×'+ n : '' }
function pressure(p:number) { return format(p*pressureFactor(props.study))+' '+props.study.pressureUnit }
const geometry = computed(() => {
  const w=width.value
  const left=176, right=Math.round(w*.475), center=(left+right)/2, primary=Math.round(.676*w), secondary=Math.round(w*.90)
  const joint=Math.round((primary+secondary)/2), branch=Math.round((right+primary-36)/2)
  return {w,left,right,center,primary,secondary,joint,branch}
})
type Line = { key:keyof HeliumFlow; path:string; valve?:[number,number,number]; label?:string; index?:number }
const lines = computed<Line[]>(() => {
  const {right:r,center:c,primary:p,secondary:s,joint:j,branch:b}=geometry.value
  const study=props.study
  const pipes:Line[] = [
    {key:'vent',path:'M'+(c-43)+' 7H'+(c-26)+'V57',valve:[c-26,28,90],label:ventLabels.vent},
    {key:'purge',path:'M'+(c+43)+' 7H'+(c+60)+'V57',valve:[c+60,28,90],label:ventLabels.purge},
    {key:'fill',path:'M53 42H135V146',valve:[102,42,0],label:'充氦'},
    {key:'return',path:'M135 146H82',valve:[107,146,180],label:'回收'},
    {key:'part',path:'M135 234H82',valve:[107,234,180],label:'预抽'},
    {key:'partLink',path:'M135 234V146'},
    {key:'partVent',path:'M135 274V234',valve:[135,254,-90],label:ventLabels.partVent},
    {key:'stub',path:'M135 146H'+(c-58)},
    {key:'test',path:'M'+r+' 146H'+(p-36),valve:[b,146,0],label:'检漏'},
    {key:'fore',path:'M'+(p+36)+' 146H'+(s-36)},
  ]
  // A shared valve is upstream of the manifold. Separate ports each have their own isolation valve.
  const header=r+50
  if(shared.value)pipes.push({key:'main',path:'M'+r+' 96H'+header+'V'+(56-extra.value),valve:[r+25,96,0],label:'主抽'})
  rows.value.forEach(({index,y,boosted},i)=>{
    const port=72+i*14
    const from=shared.value?'M'+header+' '+y:'M'+r+' '+port+'H'+(r+12+i*14)+'V'+y
    pipes.push({key:'main',index,path:from+'H'+(boosted?p-56:s-36),
      valve:shared.value?undefined:[p-80,y,0],label:'主抽'})
    if(boosted){
      pipes.push({key:'roots',index,path:'M'+(p-56)+' '+y+'H'+(p-36)+'M'+(p+36)+' '+y+'H'+j})
      pipes.push({key:'main',index,path:'M'+j+' '+y+'H'+(s-36)})
      pipes.push({key:'bypass',index,path:'M'+(p-56)+' '+y+'V'+(y-46)+'H'+j+'V'+y,valve:[p,y-46,0]})
    }
  })
  if (study.holding!=='无') pipes.push(parallel.value
    ? {key:'hold',path:'M'+r+' 201H'+(p-56)+'V234H'+(p-36),valve:[b,201,0],label:'维持'}
    : {key:'hold',path:'M'+j+' 146V234H'+(s-36),valve:[j,194,90],label:'维持'})
  return pipes
})
type Pump = {key:'main'|'part'|'return'|'test'|'fore'|'roots'|'hold';x:number;y:number;name:string;role:string;index?:number}
const pumps = computed(() => {
  const s=props.study
  const {primary:p,secondary:t}=geometry.value
  const items:Pump[] = [
    {key:'part',x:45,y:234,name:model(s,'partPump'),role:'工件预抽泵'},
    {key:'return',x:45,y:146,name:model(s,'recoverPump'),role:'氦回收泵'},
    {key:'test',x:p,y:146,name:model(s,'detector'),role:s.mode},
    {key:'fore',x:t,y:146,name:model(s,'backing'),role:'仪器前级'},
    ...(s.holding!=='无'?[{key:'hold',x:parallel.value?p:t,y:234,name:model(s,'holding'),role:s.connection} as const]:[]),
  ]
  for(const {index,group,y,boosted} of rows.value){
    if(boosted)items.push({key:'roots',index,x:p,y,name:model(group,'wau'),role:'罗茨泵'})
    items.push({key:'main',index,x:t,y,name:model(group,'sv'),role:boosted?'旋片前级':'主抽泵'})
  }
  return items.map(item=>{
    const max=item.x===45?12:21
    let visible=''
    for(const ch of item.name) {
      if((visible+ch).replace(/[^\x00-\x7f]/g,'xx').length>=max)break
      visible+=ch
    }
    const prefix=item.index===undefined?'':'第 '+(item.index+1)+' 组 · '
    return {...item,id:item.key+(item.index??''),prefix,visible:item.name===visible?visible:visible+'…'}
  })
})
const dots = computed(() => Math.min(24,Math.max(0,Math.round(24*(Math.log10(Math.max(frame.value.pressure,1e-5))+4)/7))))
function direction(key:keyof HeliumFlow) {
  if(key==='stub')return frame.value.charging || frame.value.partVenting ? 1 : -1
  if(key==='partLink')return frame.value.partVenting ? 1 : -1
  return 1
}
const legend = {air:'抽气 / 复压',he:'氦气',nitrogen:'N₂ 氮气清扫',aux:'维持泵',off:'隔离'}
const selected = ref<string>()
function toggle(key:string){
  selected.value=selected.value===key ? undefined : key
}
watch([()=>props.three,page],()=>{selected.value=undefined})
watch(pumps,items=>{if(!items.some(item=>item.id===selected.value))selected.value=undefined})
const detail=computed(()=>{
  const pump=pumps.value.find(item=>item.id===selected.value)
  if(!pump)return
  const s=props.study,r=props.result,f=frame.value
  const group=s.pumpGroups[pump.index??0],branch=f.branches[pump.index??0]
  const pumpRate='本组抽速 '+format(branch.pumpSpeed)+' L/s'
  const effective='箱口贡献 '+format(branch.speed)+' L/s'
  const pipe='支管 '+group.mainPipe+' · Ø'+group.mainDiameter+' mm × '+group.mainLength+' m'
  const part='工件绝压 '+pressure(f.partPressure)
  const fore='前级绝压 '+pressure(f.forePressure)
  const state=(()=>{
    switch(pump.key) {
      case 'main': return [f.main?'主抽阀开':'主抽隔离','旋片抽速 '+group.svSpeed+' m³/h',pumpRate,effective,pipe]
      case 'roots': return [!f.main?'主抽隔离':branch.bypass?'压差旁通':'增压中','罗茨抽速 '+group.wauSpeed+' m³/h','允许压差 '+pressure(+group.maxDelta),pumpRate,effective,pipe]
      case 'test': return [f.detector?'入口接通':'入口隔离',s.mode,'入口上限 '+pressure(+s.maxInlet),f.detector?'入口绝压 '+pressure(f.inletPressure):'检漏管 '+s.testPipe]
      case 'fore': return ['维持仪器前级真空','单泵抽速 '+s.backingSpeed+' m³/h',fore,'前级管 '+s.forePipe]
      case 'hold': return [f.holding?'维持阀开':'维持阀关','单泵抽速 '+s.holdingSpeed+' m³/h',parallel.value?'检漏阶段仪器分流比 '+format(100*r.split)+'%':fore,'维持管 '+s.holdPipe]
      case 'part': return [f.partVacuum?'预抽中':'预抽阀关',s.partPump==='手动时长'?'预抽时间 '+s.partTime+' s':'抽速 '+s.partSpeed+' m³/h',part,'预抽终压 '+pressure(+s.partTarget)]
      case 'return': return [f.recovering?'回收中':'回收阀关',s.recoverPump==='手动时长'?'回收时间 '+s.recoverTime+' s':'标态流量 '+s.recoverSpeed+' m³/h',part,'回收率 '+s.recovery+'%']
    }
  })()
  return {name:pump.prefix+pump.name+' · '+(pump.key==='test'?'质谱检漏仪':pump.role),state}
})
</script>

<template>
  <div ref="viewport" class="he-scene" @keydown.esc="selected=undefined">
    <div v-if="total>1 || shared" class="he-groups">
      <strong>{{study.mainConnection}} · {{total}} 组</strong>
      <span v-if="shared">公共主管 {{study.mainPipe}} · Ø{{study.mainDiameter}} mm × {{study.mainLength}} m</span>
      <template v-if="total>pageSize">
        <span role="status">显示第 {{indices[0]+1}}～{{indices[indices.length-1]+1}} 组，计算包含全部泵组</span>
        <button type="button" class="pdm-secondary-action" :disabled="page===0" @click="page--">上一页</button>
        <button type="button" class="pdm-secondary-action" :disabled="(page+1)*pageSize>=total" @click="page++">下一页</button>
      </template>
    </div>
    <template v-if="three && !unavailable">
      <Assembly :study="study" :frame="frame" :state="state" :direction="direction" :active="active" :indices="indices"
        :gas-in-part="gasInPart" :opening="opening" @unavailable="unavailable=true" />
      <div class="he-valves">
        <span v-for="(name,key) in ventLabels" :key="key" :class="flow[key]==='off'?'':flow[key]">
          {{name}}{{flow[key]==='off'?'关':'开'}}
        </span>
      </div>
    </template>
    <template v-else>
      <div v-if="three" role="status" class="he-note">当前环境无法显示三维模型，已切换至二维气路。</div>
      <div class="he-diagram">
        <svg :width="geometry.w" :height="282+extra" :viewBox="[0,-extra,geometry.w,282+extra].join(' ')" role="group" :aria-label="'真空箱氦检气路，'+result.stages[frame.stage]?.name+'，箱压 '+pressure(frame.pressure)">
          <defs>
            <linearGradient :id="id+'steel'" x1="0" y1="0" x2="0" y2="1">
              <stop stop-color="var(--pdm-surface)" />
              <stop offset=".45" stop-color="var(--metal)" />
              <stop offset="1" stop-color="var(--shade)" />
            </linearGradient>
          </defs>
          <g v-if="extra" :transform="'translate(10 '+(8-extra)+')'">
            <rect :width="geometry.right-16" :height="26+rows.length*25" rx="6" fill="var(--pdm-surface)"/>
            <g v-for="(title,i) in ['组别','支管','泵组抽速 L/s','箱口贡献 L/s']" :key="title"
              :transform="'translate('+((geometry.right-16)*columns[i])+ ' 0)'">
              <text y="17" font-weight="600" class="caption">{{title}}</text>
              <text v-for="(values,j) in readings" :key="j" :y="42+j*25">{{values[i]}}</text>
            </g>
          </g>
          <g :transform="'translate('+geometry.center+' 146)'">
            <text x="-59" y="-135" class="caption">外气</text>
            <text x="29" y="-135" font-weight="600" class="nitrogen">N₂</text>
            <rect :x="geometry.left-geometry.center" y="-92" :width="geometry.right-geometry.left" height="184"
              :rx="cylindrical?33:9" :fill="'url(#'+id+'steel)'" stroke="var(--edge)" stroke-width="1.5"/>
            <rect :x="geometry.left-geometry.center+8" y="-84" :width="geometry.right-geometry.left-16" height="168"
              :rx="cylindrical?26:4" fill="var(--pdm-surface)" stroke="var(--edge)"/>
            <circle v-for="n in dots" :key="n" :cx="(n*37%139)-69+3*Math.cos(time+n)" :cy="(n*47%132)-66+3*Math.sin(time-n)"
              r="1.6" fill="var(--edge)" opacity=".55"/>
            <ellipse v-if="cylindrical" cy="-86" :rx="geometry.center-geometry.left-8" ry="10" fill="var(--metal)" stroke="var(--edge)"/>
            <g v-else>
              <rect :x="geometry.left-geometry.center-4" y="-98" :width="geometry.right-geometry.left+8" height="12" rx="2" fill="var(--metal)" stroke="var(--edge)"/>
              <circle v-for="n in 8" :key="n" :cx="(n-4.5)*(geometry.right-geometry.left-10)/7" cy="-92" r="2" fill="var(--edge)"/>
            </g>
            <text y="-55" font-weight="600">{{cylindrical?'圆柱箱':'真空箱'}} · 有效 {{format(result.freeVolume)}} L</text>
            <text y="-36">{{pressure(frame.pressure)}}</text>
            <rect x="-58" y="-23" width="116" height="46" rx="12" :fill="gasInPart?'var(--tint)':'var(--metal)'" stroke="var(--edge)"/>
            <text y="-4" font-weight="600" :class="{he:gasInPart}">工件{{quantity(study.quantity)}}{{gasInPart?' · '+Number(frame.heliumPercent.toFixed(1))+'% He':''}}</text>
            <text y="14" class="caption">{{pressure(frame.partPressure)}}</text>
            <g v-if="flow.leak==='he'">
              <circle v-for="i in 5" :key="i" :cx="58+(time*14+i*4)%20" :cy="6*Math.sin(i*5+time)" r="1.9" fill="var(--he)"/>
            </g>
            <g v-if="frame.purging" fill="var(--nitrogen)">
              <circle v-for="i in 7" :key="i" :cx="60-(time*36+i*17)%119" :cy="-74+3*Math.sin(i+time*5)" r="1.8"/>
            </g>
            <text y="51" class="caption">{{study.shape==='直接输入'?'容积输入':cylindrical?'Ø'+study.diameter+' × '+study.height+' mm':study.length+' × '+study.width+' × '+study.height+' mm'}}</text>
            <text y="69" class="caption">{{result.stages[frame.stage]?.name}}</text>
          </g>
          <path d="M126 274H144M129 278H141" stroke="var(--edge)" stroke-width="1.5"/>
          <text x="162" y="277" class="caption">外气</text>
          <g transform="translate(44 42)" stroke="var(--edge)">
            <rect x="-13" y="13" width="26" height="40" rx="8" :fill="'url(#'+id+'steel)'"/>
            <rect x="-5" y="7" width="10" height="8" fill="var(--he)"/>
            <circle r="9" fill="var(--pdm-surface)"/>
            <path d="M0 2L4 -5" stroke="var(--he)" stroke-width="2"/>
            <text y="38" class="he" stroke="none" font-weight="bold">He</text>
            <text y="-17" stroke="none">{{study.concentration}}% 氦</text>
          </g>
          <g v-for="(line,i) in lines" :key="i" :class="state(line.key,line.index)" fill="none" stroke="currentColor">
            <path :d="line.path" :stroke-width="line.key==='main' || line.key==='roots'?5:3.5" stroke-linejoin="round"/>
            <path v-if="state(line.key,line.index)!=='off'" :d="line.path" stroke="var(--pdm-surface)" stroke-width="1.8"
              stroke-dasharray="5 14" :stroke-dashoffset="-time*36%19*direction(line.key)"/>
            <g v-if="line.valve" :transform="'translate('+line.valve[0]+' '+line.valve[1]+')'">
              <g :transform="'rotate('+line.valve[2]+')'">
                <path d="M-9 -7L9 7V-7L-9 7Z" :fill="state(line.key,line.index)==='off'?'var(--pdm-surface)':'currentColor'" stroke-width="1.6"/>
                <path v-if="state(line.key,line.index)==='off'" d="M0 -9V9" stroke="var(--edge)" stroke-width="2"/>
                <path v-else d="M-4 -3L1 0L-4 3" stroke="var(--pdm-surface)" stroke-width="1.9"/>
              </g>
              <text v-if="line.label" stroke="none" :x="line.valve[2]===90?-43:line.valve[2]===-90?43:0" :y="Math.abs(line.valve[2])===90?4:-15" class="caption">{{line.label}}{{state(line.key,line.index)==='off'?'关':'开'}}</text>
            </g>
          </g>
          <g v-for="pump in pumps" :key="pump.id" :transform="'translate('+pump.x+' '+pump.y+')'" :class="state(pump.key,pump.index)"
            class="he-equipment" role="button" tabindex="0" :aria-label="'查看'+pump.prefix+pump.role+' '+pump.name+'的参数和状态'"
            :aria-expanded="selected===pump.id" :aria-controls="id+'detail'" @click="toggle(pump.id)"
            @keydown.enter.prevent="toggle(pump.id)" @keydown.space.prevent="toggle(pump.id)">
            <rect x="-42" y="-22" width="84" height="46" rx="7" fill="transparent" class="he-focus"/>
            <g stroke="var(--edge)" stroke-width="1.25">
              <rect x="-36" y="-17" width="72" height="34" rx="4" :fill="'url(#'+id+'steel)'"/>
              <rect x="-37" y="17" width="74" height="4" rx="1" fill="var(--edge)"/>
              <g v-if="pump.key==='test'">
                <rect x="-30" y="-12" width="38" height="22" rx="2" fill="var(--pdm-surface)"/>
                <path d="M-27 4h6l3 -10 4 11 5 -7 4 6H5" stroke="currentColor" stroke-width="2" fill="none"/>
                <circle cx="26" cy="-9" r="3" fill="currentColor"/>
                <path v-for="i in 4" :key="i" :d="'M13 '+(i*4-6)+'h16'"/>
              </g>
              <g v-else>
                <rect x="6" y="-12" width="32" height="24" rx="4" fill="currentColor"/>
                <path v-for="i in 5" :key="i" :d="'M'+(6+i*5)+' -9v18'" stroke="var(--pdm-surface)"/>
                <g v-if="pump.key==='roots'">
                  <g v-for="n in [-1,1]" :key="n" :transform="'translate('+(-15+n*9)+' 0)'">
                    <circle r="10" fill="var(--pdm-surface)"/>
                    <rect x="-4" y="-9" width="8" height="18" rx="4" fill="currentColor"
                      :transform="'rotate('+((state(pump.key,pump.index)==='air'?time*95*n:0)+45*n)+')'"/>
                  </g>
                </g>
                <g v-else transform="translate(-15 0)">
                  <circle r="13" fill="var(--pdm-surface)"/>
                  <circle cy="3" r="8.5" fill="var(--metal)"/>
                  <path d="M-9 0H9" :transform="'rotate('+(flow[pump.key]==='off'?-30:time*110)+')'" stroke-width="3" stroke="currentColor"/>
                </g>
              </g>
            </g>
            <text y="-24" font-weight="600"><title>{{pump.name}}</title>{{pump.visible}}</text>
            <text y="37" class="caption">{{pump.key==='main' && total>1?pump.prefix:''}}{{pump.key==='roots' && state('bypass',pump.index)==='air'?'压差旁通':pump.key==='test' && !frame.detector?'入口隔离':pump.role}}</text>
          </g>
          <text :x="geometry.joint" y="133" class="caption">{{study.forePipe}}</text>
          <g v-for="row in rows" :key="row.index">
            <text v-if="!row.boosted" :x="geometry.primary" :y="row.y-15" class="caption">旋片泵直抽</text>
          </g>
          <g :transform="'translate('+(parallel?geometry.secondary:geometry.primary)+' 234)'">
            <text y="-7" class="caption">仪器前级压力</text>
            <text y="13">{{pressure(frame.forePressure)}}</text>
          </g>
          <text v-if="study.holding==='无'" :x="parallel?geometry.primary:geometry.secondary" y="238" class="caption">未配置维持泵</text>
        </svg>
      </div>
      <div v-if="detail" :id="id+'detail'" class="he-detail">
        <b>{{detail.name}}</b>
        <span v-for="(item,i) in detail.state" :key="i">{{item}}</span>
        <button type="button" class="pdm-secondary-action" @click="selected=undefined">收起</button>
      </div>
    </template>
    <div class="he-key">
      <span v-for="(name,color) in legend" :key="color"><i :class="color"></i>{{name}}<template v-if="color==='nitrogen' && frame.purging"> · {{study.purgeFlow}} L/min</template></span>
      <span>气路示意 · 非等比例</span>
      <span v-if="(!three||unavailable)&&!detail">点击泵或仪器查看参数</span>
    </div>
  </div>
</template>

<style scoped>
.he-scene {
  --edge:color-mix(in srgb,#7491a7 66%,var(--pdm-text));
  --metal:color-mix(in srgb,var(--edge) 15%,var(--pdm-surface));
  --shade:color-mix(in srgb,var(--edge) 29%,var(--pdm-surface));
  --he:light-dark(#1666b9,#86c3ff);
  --nitrogen:light-dark(#7644b2,#c8a1ff);
  --tint:color-mix(in srgb,var(--he) 13%,var(--pdm-surface));
  border-radius:12px; min-width:0; max-width:100%; overflow:hidden; font-family:var(--pdm-font-ui);
  background:color-mix(in srgb,var(--metal) 36%,var(--pdm-surface));
}
.air{color:light-dark(#00866e,#4bd5ab)}
.he{color:var(--he)}
.nitrogen{color:var(--nitrogen)}
.off{color:color-mix(in srgb,var(--edge) 50%,var(--pdm-surface))}
.aux{color:light-dark(#ba630d,#ffae64)}
.he-diagram{overflow-x:auto;max-width:100%}
.he-groups{display:flex;gap:6px 12px;align-items:center;justify-content:flex-end;flex-wrap:wrap;padding:6px 10px 4px}
.he-groups strong{margin-right:auto}
.he-groups span{font-size:var(--pdm-font-size-caption);color:var(--pdm-text-soft)}
.he-equipment{cursor:pointer;outline:none}
.he-equipment:is(:hover,:focus-visible,[aria-expanded=true]) .he-focus{stroke:var(--pdm-theme-accent);stroke-width:2}
.he-equipment:focus-visible .he-focus{stroke-dasharray:4 2}
.he-detail{margin:2px 10px 4px;border-radius:8px;background:var(--pdm-surface);display:flex;align-items:center;
  gap:5px 14px;flex-wrap:wrap;padding:6px 10px;overflow-wrap:anywhere;font-size:var(--pdm-font-size-body)}
.he-detail button{margin-left:auto}
svg{display:block;margin:auto}
svg text{fill:var(--pdm-text);text-anchor:middle;font-family:inherit;font-size:var(--pdm-font-size-body);font-variant-numeric:tabular-nums}
svg .caption,.he-key,.he-note{fill:var(--pdm-text-soft);color:var(--pdm-text-soft);font-size:var(--pdm-font-size-caption)}
svg text.he{fill:var(--he)}
svg text.nitrogen{fill:var(--nitrogen)}
.he-key,.he-note,.he-valves{display:flex;gap:5px 18px;justify-content:center;flex-wrap:wrap;padding:6px 8px 10px}
.he-valves{padding-bottom:0;color:var(--pdm-text-soft);font-size:var(--pdm-font-size-body)}
.he-valves .air,.he-valves .nitrogen{font-weight:600}
.he-key i{display:inline-block;width:16px;border-top:3px solid currentColor;margin:0 5px 3px 0}
</style>
