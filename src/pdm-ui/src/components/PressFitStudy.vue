<script setup lang="ts">
import { computed, defineAsyncComponent, onBeforeUnmount, ref, shallowRef, watch } from 'vue'
import { useStudyRecord, type StudyProps } from '../designTools/useStudyRecord'
import StudyProjectInfo from './StudyProjectInfo.vue'
import { createClientUuid } from '../clientId'
import { analyzePressFit, atStroke, describeMode, fmt, newPressFit, pressFitApi, short, type PressFit, type PressResult } from '../designTools/pressFit'
import GageHistory from './GageHistory.vue'
import GageStudyDate from './GageStudyDate.vue'
import PressFitForm from './PressFitForm.vue'
import PressFitPlot from './PressFitPlot.vue'
import PressFitResults from './PressFitResults.vue'
import './gageStudy.css'

const PressFitAssembly = defineAsyncComponent(() => import('./PressFitAssembly.vue'))
const props = defineProps<StudyProps>()
const study = ref(newPressFit(true))
const comparison = shallowRef<{name:string;result:PressResult}>()
const ratio = ref(.6)
const playing = ref(false)
const sim = computed(() => tab.value === 'simulation')
const analysis = computed(() => analyzePressFit(study.value))
const result = computed(() => analysis.value.result)
const validation = computed(() => analysis.value.error || (!study.value.date ? '请选择日期。' : ''))
const canPlay = computed(() => !!result.value && Number.isFinite(result.value.typical.force) && props.active && !busy.value)
const reportNumber = computed(() => saved.value ? 'PF-' + saved.value.id.toUpperCase() : '未保存')
const metrics = computed(() => [
  ['典型压入力', fmt(result.value?.typical.force), 'kN', '全长压合时'],
  ['高值压入力', fmt(result.value?.high.force), 'kN', '过盈与摩擦取高值'],
  ['接触压力', fmt(result.value?.typical.pressure), 'MPa', '典型工况 · 平均值'],
])

const {tab,busy,printing,dirty,message,saved,printRoot,replace,reset,save,openRecord,print} = useStudyRecord(props,study,{
  name:'压装', type:'press-fit', route:pressFitApi, create:newPressFit, invalid:()=>validation.value,
  changed:pause, replaced:()=>{ratio.value=.6;comparison.value=undefined},
  restore(data){
    const restored = Object.assign(newPressFit(),{shaftGrade:'',hubGrade:'',shaftTemper:'',hubTemper:'',shaftYieldBasis:'',hubYieldBasis:''},data,{frictionMode:data.frictionMode ?? 'saved'})
    if (analyzePressFit(restored).error) throw new Error()
    return restored
  }
})
onBeforeUnmount(pause)

let animation = 0
function pause() {
  cancelAnimationFrame(animation)
  playing.value = false
}
function play() {
  if (playing.value) return pause()
  if (!canPlay.value) return
  if (ratio.value >= 1) ratio.value = 0
  const duration = 6000
  const start = performance.now() - ratio.value * duration
  playing.value = true
  function frame(t:number) {
    ratio.value = Math.min(1,Math.max(0,(t-start)/duration))
    if (ratio.value >= 1) pause()
    else animation = requestAnimationFrame(frame)
  }
  animation = requestAnimationFrame(frame)
}
watch([tab,canPlay],pause)
function copy() {
  const old = study.value
  const baseline = result.value
  const name = old.item.trim() || '方案'
  replace({...old,id:createClientUuid(),item:name.slice(0,74)+' · 副本'})
  if (baseline && !baseline.error) comparison.value = {name,result:baseline}
  dirty.value = true
  message.value = '已复制参数。修改后可在压装仿真中对比原方案。'
}
</script>

<template>
  <div class="gs-root pf-root">
    <el-tabs v-model="tab" class="gs-tabs" aria-label="压装分析页签" :inert="busy">
      <el-tab-pane label="记录查询" name="history"/><el-tab-pane label="参数录入" name="input"/>
      <el-tab-pane label="压装仿真" name="simulation"/><el-tab-pane label="分析报告" name="report"/>
    </el-tabs>
    <header v-if="tab!=='history'" class="gs-toolbar">
      <div class="gs-line" :inert="busy">
        <button class="pdm-secondary-action" @click="reset(true)">载入示例</button>
        <button class="pdm-secondary-action" @click="copy">复制方案</button>
        <small>常温冷压 · 圆柱配合</small>
      </div>
      <div class="gs-actions">
        <GageStudyDate v-model="study.date" :disabled="busy"/>
        <button class="pdm-secondary-action" :disabled="busy || !!validation" @click="print">导出</button>
        <button class="pdm-danger-action" :disabled="busy" @click="reset()">清空</button>
        <button data-pdm-primary :disabled="busy || !!validation || !!saved" @click="save">{{saved?'已保存':'保存'}}</button>
      </div>
    </header>
    <p v-if="message" class="gs-msg" role="status">{{message}}</p>
    <GageHistory v-if="tab==='history'" :token="token" :active="active" :route="pressFitApi" study-name="压装分析" record-prefix="PF" :inert="busy" @create="reset()" @open="openRecord"/>
    <div v-else class="gs-body" :inert="busy && !printing">
      <div v-if="tab==='input'||sim" class="gs-stack pf-workspace">
        <StudyProjectInfo v-if="!sim" :study="study" :projects="projects"/>
        <div v-else class="gs-line pf-summary">
          <b>{{study.item || '未命名方案'}}</b><span>{{study.shaftMaterial}}轴 / {{study.hubMaterial}}套</span>
          <span>{{describeMode(study)}}</span>
          <template v-if="result">
            <span>配合直径 {{short(result.g.d)}} mm</span><span>有效压合长度 {{short(result.g.length)}} mm</span>
            <span>直径过盈量 {{short(result.g.delta)}} μm</span><span>{{study.lube}}</span>
          </template>
          <button class="pdm-secondary-action" @click="tab='input'">修改参数</button>
        </div>
        <div :class="sim?'gs-stack':'pf-columns'">
          <PressFitForm v-if="!sim" :study="study" :result="result"/>
          <div class="gs-stack pf-output">
            <div class="gs-entry pf-metrics">
              <div class="gs-metrics" aria-live="polite">
                <article v-for="[name,value,unit,hint] in metrics" :key="name" class="pdm-stat-card">
                  <span>{{name}}</span>
                  <strong>{{value==='—'?'待计算':value}}<small v-if="value!=='—'"> {{unit}}</small></strong>
                  <small>{{hint}}</small>
                </article>
              </div>
            </div>
            <p v-if="validation" role="alert">{{validation}}</p>
            <template v-if="result">
              <div v-if="result.warnings.length" class="pf-warning" role="status">
                <p v-for="w in result.warnings" :key="w">{{w}}</p>
              </div>
              <div class="gs-stack pf-simulation">
                <div class="pf-views" :class="{'is-expanded':sim}">
                  <PressFitAssembly v-if="sim" :active="active" :geometry="result.g" :ratio="ratio"/>
                  <PressFitPlot :result="result" :ratio="ratio"/>
                  <PressFitPlot :result="result" :ratio="ratio" section/>
                </div>
                <section class="gs-panel pf-motion">
                  <div class="gs-line pf-playback">
                    <button data-pdm-primary :disabled="!canPlay" @click="play">{{playing?'暂停':ratio===1?'重播':'播放'}}</button>
                    <label>行程<input type="range" aria-label="压入行程" min="0" max="1" step=".001" :value="ratio"
                      :aria-valuetext="fmt(ratio*result.g.length)+' mm'" @input="pause();ratio=($event.target as HTMLInputElement).valueAsNumber"></label>
                    <output>{{fmt(ratio*result.g.length)}} mm</output>
                    <span>当前压入力　<b>{{fmt(atStroke(result.typical,ratio))}} kN</b></span>
                    <button v-if="!sim" class="pdm-secondary-action" @click="tab='simulation'">三维仿真</button>
                  </div>
                  <div class="gs-line pf-summary">
                    <small>线弹性估算 · {{result.check}} · 需试装验证</small>
                    <span v-if="!result.error">全长估算范围　{{fmt(result.low.force)}} ～ {{fmt(result.high.force)}} kN</span>
                  </div>
                </section>
              </div>
              <PressFitResults v-if="sim" :study="study" :result="result" :comparison="comparison"/>
            </template>
          </div>
        </div>
      </div>
      <p v-if="tab==='report' && validation" role="alert">{{validation}}</p>
      <Teleport v-if="(tab==='report'||printing) && result && !validation" to="body" :disabled="!printing">
        <div ref="printRoot" class="gs-report" :class="{'cycle-time-print print-root':printing}">
          <PressFitResults :study="study" :result="result" :document-number="reportNumber" :printing="printing"/>
        </div>
      </Teleport>
    </div>
  </div>
</template>

<style scoped>
.pf-root .gs-toolbar{display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap}
.pf-root .gs-actions{margin-left:auto;flex-wrap:wrap}
.pf-root :deep(small){font-size:var(--pdm-font-size-caption);color:var(--pdm-text-soft);font-weight:400}
.pf-workspace{padding:3px 4px 14px;gap:10px}
.pf-columns{display:grid;grid-template-columns:minmax(400px,39fr) minmax(0,61fr);gap:14px;align-items:start}
.pf-views{display:grid;gap:10px;grid-template-columns:minmax(0,1fr)}
.pf-views.is-expanded{grid-template-columns:repeat(3,minmax(0,1fr))}
.pf-views :deep(.gs-line){min-height:28px}
.pf-root .pf-metrics{height:auto;display:block;min-width:0}
.pf-root .pf-metrics .pdm-stat-card{min-width:0;justify-content:center}
.pf-metrics .pdm-stat-card:first-child strong,.pf-playback b{color:var(--pdm-theme-accent)}
.pf-root .pf-metrics .pdm-stat-card strong{font-size:clamp(22px,2cqw,32px);overflow-wrap:anywhere}
.pf-metrics strong small{font-size:var(--pdm-font-size-body)}
.pf-playback label{flex:1;min-width:min(100%,160px)}
.pf-root .pf-playback input[type=range]{flex:1;min-width:60px;height:22px;padding:0;accent-color:var(--pdm-theme-accent);border:none;cursor:pointer}
.pf-playback input::-webkit-slider-runnable-track{background:var(--pdm-container-border,var(--pdm-border));border-radius:999px;height:6px}
.pf-playback input::-webkit-slider-thumb{margin-top:-5px}
.pf-playback output,.pf-playback span{font-variant-numeric:tabular-nums;min-width:70px}
.pf-playback b{font-size:16px}
.pf-root .pf-summary{gap:6px 18px;overflow-wrap:anywhere}
.pf-summary>*:last-child{margin-left:auto}
.pf-warning{color:var(--pdm-orange);padding:4px 10px;border-radius:8px;background:color-mix(in srgb,var(--pdm-orange) 7%,var(--pdm-surface))}
@container(min-width:1161px){.pf-views:not(.is-expanded){grid-template-columns:repeat(2,minmax(0,1fr))}}
@container(max-width:1160px){.pf-motion{order:-1}.pf-views.is-expanded{grid-template-columns:repeat(2,minmax(0,1fr))}.pf-views.is-expanded :deep(.pf-assembly){grid-column:1/-1}}
@container(max-width:960px){.pf-columns{grid-template-columns:minmax(0,1fr)}.pf-root .pf-summary>*:last-child{margin-left:0}}
@container(max-width:750px){.pf-views.is-expanded{grid-template-columns:minmax(0,1fr)}.pf-root .gs-metrics{grid-template-columns:repeat(auto-fit,minmax(min(175px,100%),1fr))}}
</style>
