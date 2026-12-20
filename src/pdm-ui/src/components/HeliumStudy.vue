<script setup lang="ts">
import { computed, ref, shallowRef, watch } from 'vue'
import { createClientUuid } from '../clientId'
import { analyzeHelium, heliumApi } from '../designTools/helium'
import { clonePlan, newPlan, overview, pumps, restorePlan, type Snapshot } from '../designTools/heliumDisplay'
import { useStudyRecord, type StudyProps } from '../designTools/useStudyRecord'
import GageStudyDate from './GageStudyDate.vue'
import GageHistory from './GageHistory.vue'
import StudyProjectInfo from './StudyProjectInfo.vue'
import HeliumForm from './HeliumForm.vue'
import HeliumPlayer from './HeliumPlayer.vue'
import HeliumResults from './HeliumResults.vue'
import './gageStudy.css'

const props=defineProps<StudyProps>()
const study=ref(newPlan(true))
const analysis=computed(()=>analyzeHelium(study.value))
const result=computed(()=>analysis.value.result)
const validation=computed(()=>{
  if(!study.value.date)return '请选择分析日期。'
  if([study.value.power,study.value.cost].some(v=>v.trim()&&!(Number.isFinite(+v)&&+v>=0)))return '请填写非负的装机功率和成本，或留空。'
  return analysis.value.error
})
const baselines=shallowRef<Snapshot[]>([])
const player=ref<InstanceType<typeof HeliumPlayer>>()
const {tab,busy,printing,dirty,message,saved,printRoot,replace,reset,save,openRecord,print}=useStudyRecord(props,study,{
  name:'氦检',type:'helium',route:heliumApi,create:newPlan,invalid:()=>validation.value,
  changed:()=>player.value?.pause(),replaced:()=>player.value?.seek(0),
  revisions:[1,2],maxRecordLength:128000,
  restore(data){
    const plan=restorePlan(data)
    if(analyzeHelium(plan).error)throw new Error()
    return plan
  }
})
const sim=computed(()=>tab.value==='simulation')
const body=ref<HTMLElement>()
watch(tab,()=>{if(body.value)body.value.scrollTop=0},{flush:'post'})
const comparisons=computed(()=>[...(result.value?[{study:study.value,result:result.value}]:[]),...baselines.value].map(c=>({
  // 对比表共用行标题和单位，各参照列按当前方案的单位显示。
  name:c.study.item,values:overview(c,study.value)
})))
function remember(){
  if(!result.value||validation.value)return false
  if(baselines.value.length>=3){
    message.value='已保留三组对比方案，请在方案对比中移除一组。'
    return false
  }
  baselines.value=[...baselines.value,{study:clonePlan(study.value),result:result.value}]
  message.value='当前参数已加入本次对比，可继续修改或打开已保存的方案。'
  return true
}
function copy(){
  if(!remember())return
  const s=study.value
  replace({...clonePlan(s),id:createClientUuid(),item:(s.item.trim()||'方案').slice(0,74)+' · 副本'})
  dirty.value=true
  message.value='已复制参数，原方案已加入本次对比。'
}
function remove(i:number){
  baselines.value=baselines.value.filter((_,index)=>index!==i)
  message.value=''
}
</script>
<template>
  <div class="gs-root he-root">
    <el-tabs v-model="tab" class="gs-tabs" aria-label="氦检分析页签" :inert="busy">
      <el-tab-pane label="记录查询" name="history"/><el-tab-pane label="参数录入" name="input"/>
      <el-tab-pane label="动态仿真" name="simulation"/><el-tab-pane label="方案对比" name="compare"/>
      <el-tab-pane label="分析报告" name="report"/>
    </el-tabs>
    <header v-if="tab!=='history'" class="gs-toolbar" :inert="busy">
      <div class="gs-line">
        <button class="pdm-secondary-action" @click="reset(true)">载入示例</button>
        <button class="pdm-secondary-action" :disabled="!!validation" @click="copy">复制方案</button>
        <button class="pdm-secondary-action" :disabled="!!validation" @click="remember">加入对比</button>
        <small>单箱 · 内充氦 · 工程估算</small>
      </div>
      <div class="gs-actions">
        <GageStudyDate v-model="study.date" :disabled="busy"/>
        <button class="pdm-secondary-action" :disabled="busy||!!validation" title="导出当前方案分析报告" @click="print">导出</button>
        <button class="pdm-danger-action" :disabled="busy" @click="reset()">清空</button>
        <button data-pdm-primary :disabled="busy||!!validation||!!saved" @click="save">{{saved?'已保存':'保存'}}</button>
      </div>
    </header>
    <p v-if="message" class="gs-msg" role="status">{{message}}</p>
    <GageHistory v-if="tab==='history'" :token="token" :active="active" :route="heliumApi" study-name="氦检分析" record-prefix="HE" :inert="busy" @create="reset()" @open="openRecord"/>
    <div v-else ref="body" class="gs-body" :inert="busy&&!printing">
      <div v-if="tab==='input'||sim" class="gs-stack he-work">
        <StudyProjectInfo v-if="!sim" :study="study" :projects="projects"/>
        <div v-else class="gs-line">
          <b>{{study.item}}</b><span>{{study.mainConnection}} · {{study.pumpGroups.length}} 组</span><span v-if="study.pumpGroups.length<=4">{{pumps(study)}}</span><span>{{study.detector}} · {{study.mode}}</span>
          <button class="pdm-secondary-action" @click="tab='input'">修改参数</button>
        </div>
        <div :class="sim?'gs-stack':'he-columns'">
          <HeliumForm v-if="!sim" :study="study"/>
          <div class="gs-stack he-output">
            <p v-if="validation" role="alert">{{validation}}</p>
            <HeliumPlayer v-if="result" ref="player" :study="study" :result="result" :expanded="sim" :active="active&&!busy" @expand="tab='simulation'"/>
            <section v-else class="gs-panel"><h3>等待有效参数</h3><p>请核对箱体尺寸、工件容积、泵组与检测条件，或载入示例体验完整循环。</p></section>
          </div>
        </div>
      </div>
      <section v-if="tab==='compare'" class="gs-panel he-compare">
        <div class="gs-line"><h3>方案对比 · {{baselines.length}} / 3 组参照</h3><button class="pdm-secondary-action" @click="tab='input'">修改参数</button></div>
        <p>点击「加入对比」保留当前参数，再更换泵组、调整管道或打开其他记录。本次对比只在页面内保留，保存与导出针对当前方案。</p>
        <p v-if="validation" role="alert">{{validation}}</p>
        <div v-if="comparisons.length" class="he-overflow"><table aria-label="氦检方案对比" :style="{minWidth:160*comparisons.length+115+'px'}">
          <thead><tr><th>项目</th><th v-for="(col,j) in comparisons" :key="j">
            {{result&&j===0?'当前 · ':''}}{{col.name}}
            <button v-if="!result||j" class="pdm-text-action" @click="remove(j-(result?1:0))">移除</button>
          </th></tr></thead>
          <tbody><tr v-for="([name,,unit],i) in comparisons[0].values" :key="name">
            <th>{{name}} {{unit}}</th><td v-for="(col,j) in comparisons" :key="j">{{col.values[i][1]}}</td>
          </tr></tbody>
        </table></div>
      </section>
      <p v-if="tab==='report'&&validation" role="alert">{{validation}}</p>
      <Teleport v-if="(tab==='report'||printing)&&result&&!validation" to="body" :disabled="!printing">
        <div ref="printRoot" class="gs-report" :class="{'cycle-time-print print-root':printing}">
          <HeliumResults :study="study" :result="result" :printing="printing" :document-number="saved?'HE-'+saved.id.toUpperCase():'未保存'"/>
        </div>
      </Teleport>
    </div>
  </div>
</template>
<style scoped>
.he-root .gs-toolbar{display:flex;justify-content:space-between;align-items:center;flex-wrap:wrap;gap:8px}
.he-root .gs-actions{margin-left:auto;flex-wrap:wrap}
.he-root :deep(small){font-size:var(--pdm-font-size-caption);color:var(--pdm-text-soft);font-weight:400}
.he-root .gs-body{container-type:size}
.he-work{padding:3px 4px 14px;gap:10px}
.he-columns{display:grid;grid-template-columns:minmax(445px,35fr) minmax(0,65fr);gap:12px;align-items:start}
.he-overflow{overflow:auto}
.he-compare td{white-space:pre-line;overflow-wrap:anywhere}
.he-compare th:first-child{width:145px}
.he-compare tbody td:first-of-type{color:var(--pdm-theme-accent);font-weight:600}
@container(min-width:1051px){.he-columns .he-output{position:sticky;top:4px;max-height:calc(100cqh - 14px);overflow:auto;padding:3px 5px 12px}}
@container(max-width:1050px){.he-columns{grid-template-columns:minmax(0,1fr)}.he-output{order:-1}}
</style>
