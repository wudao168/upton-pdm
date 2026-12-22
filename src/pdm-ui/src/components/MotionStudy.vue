<script setup lang="ts">
import {motionEntryGuide} from '../designTools/motionEntry'
import {computed,ref,shallowRef,watch} from 'vue'
import {createClientUuid} from '../clientId'
import {activeAxes,copy,cycleExceedsTarget,fmt,isDual,isLimitFailure,machineCheckVerdict,titleOf,type Axis,type MotionStudy,type MotionResult} from '../designTools/motion'
import {peakRequirement} from '../designTools/motionRequirements'
import {studyResult} from '../designTools/motionSizing'
import {adviseAxes,applyAdvice,axisControls,newVerification,openVerification,pendingGearAxes,verificationControls,verificationSnapshot,type Controls} from '../designTools/motionVerification'
import type {GearRatioTrialInput} from '../designTools/motionGearRatio'
import {calculationModes,demandError,isDemand,transmissionText} from '../designTools/motionDemand'
import {readMotionDefault,writeMotionDefault} from '../designTools/motionDefault'
import {readLibrary} from '../designTools/motionFields'
import {useStudyRecord,type StudyProps} from '../designTools/useStudyRecord'
import GageStudyDate from './GageStudyDate.vue'
import GageHistory from './GageHistory.vue'
import StudyProjectInfo from './StudyProjectInfo.vue'
import MotionForm from './MotionForm.vue'
import MotionFit from './MotionFit.vue'
import MotionGearRatios from './MotionGearRatios.vue'
import MotionPlayer from './MotionPlayer.vue'
import MotionResults from './MotionResults.vue'
import MotionOptimizer from './MotionOptimizer.vue'
import { useMotionOptimization } from '../designTools/useMotionOptimization'
import './gageStudy.css'

const props=defineProps<StudyProps & {scope:string}>()
const route='/api/design-tools/motion'
const storageKey='pdm:motion-products:v1:'+props.scope
const library=ref(readLibrary(storageKey))
const initial=readMotionDefault(props.scope)
const study=ref(initial?.study??newVerification()),axis=ref<Axis>(activeAxes(study.value)[0])
const controls=ref(initial?.controls??verificationControls())
let replacementControls:Controls|undefined
const advice=computed(()=>adviseAxes(study.value,controls.value))
watch(advice,values=>applyAdvice(study.value,values),{immediate:true})
let modes=calculationModes()
const demand=computed(()=>isDemand(study.value))
const ratioAxes=computed(()=>pendingGearAxes(study.value))
const ratioInput=computed<GearRatioTrialInput|undefined>(()=>props.active&&ratioAxes.value.length
  ? copy({study:study.value,controls:controls.value}) : undefined)
const analysis=computed(()=>{
  if(ratioAxes.value.length)return {error:'请确认 '+ratioAxes.value.join('、')+' 轴的减速比，或选择电机直连。',result:undefined}
  const invalidAxis=activeAxes(study.value).find(k=>advice.value[k]?.error)
  const error=invalidAxis?invalidAxis+' 轴 · '+advice.value[invalidAxis]?.error:demand.value?demandError(study.value):''
  return error?{error,result:undefined}:studyResult(study.value)
})
const result=computed(()=>analysis.value.result)
const guide=computed(()=>demand.value||ratioAxes.value.length?undefined:motionEntryGuide(study.value,result.value))
const output=computed(()=>result.value?.byAxis[axis.value])
const validation=computed(()=>!study.value.date?'请选择分析日期。':analysis.value.error)
const player=ref<InstanceType<typeof MotionPlayer>>(),body=ref<HTMLElement>()
const {tab,busy,printing,dirty,message,saved,printRoot,replace,reset,save,openRecord,print}=useStudyRecord(props,study,{
  name:'运动选型',type:'motion',route,create:example=>{
    replacementControls=verificationControls(example)
    return newVerification(example)
  },snapshot:verificationSnapshot,invalid:()=>validation.value,
  changed:()=>player.value?.pause(),
  replaced:()=>{
    modes=calculationModes()
    // 历史方案先保留保存时的实际速度和加减速度，避免重新推荐改变已存工况。
    controls.value=replacementControls??axisControls(false)
    replacementControls=undefined
    axis.value=activeAxes(study.value)[0]
    player.value?.seek(0)
  },
  maxRecordLength:128000,
  restore:openVerification
})
const sim=computed(()=>tab.value==='simulation')
function newScheme(){
  reset(true,example=>{
    const preferred=readMotionDefault(props.scope)
    replacementControls=preferred?.controls??verificationControls(example)
    return preferred?.study??newVerification(example)
  })
}
function setDefault(){
  if(!props.scope||!props.active||busy.value||!result.value)return
  try {
    writeMotionDefault(props.scope,study.value,controls.value)
    message.value='已设为本机默认方案。下次打开运动选型或新建方案时自动带出。'
  } catch {
    message.value='无法保存默认方案，请检查浏览器存储后重试。'
  }
}
const canShowMechanism=computed(()=>{
  const s=study.value
  const validLength=(length:number)=>Number.isFinite(length)&&length>0&&length<=1e6
  return activeAxes(s).every(k=>validLength(s.axes[k].stroke))&&(!isDual(s)||validLength(s.span))
    &&(s.mode!=='倾斜单轴'||Number.isFinite(s.angle))
})
const optimizationResult=computed(()=>{
  if(!props.active||demand.value||validation.value)return
  const current=result.value
  if(!current)return
  const missed=cycleExceedsTarget(current.cycle,study.value.target)
  if(missed||current.axes.some(k=>current.byAxis[k].checks.some(isLimitFailure)))return current
})
const showOptimization=()=>!busy.value&&!printing.value&&tab.value==='input'
const { preview:optimizationPreview, ratios:ratioComparison, running:optimizing, error:optimizationError,
  confirmedChanges, confirmedCombination, confirmedRatio } =
  useMotionOptimization(()=>study.value,()=>optimizationResult.value,showOptimization,()=>ratioInput.value)
watch(tab,()=>{if(body.value)body.value.scrollTop=0},{flush:'post'})
type Snapshot={study:MotionStudy;result:MotionResult}
const baselines=shallowRef<Snapshot[]>([])
const comparisons=computed(()=>[...(result.value?[{study:study.value,result:result.value}]:[]),...baselines.value])
function remember(){
  if(!result.value||validation.value)return false
  if(baselines.value.length>=3){message.value='已有三组参照，请移除一组后重试。';return false}
  baselines.value=[...baselines.value,copy({study:study.value,result:result.value})]
  message.value='已加入本次对比，可继续修改参数或打开其他方案。'
  return true
}
function duplicate(){
  if(!remember())return
  const s=study.value
  replacementControls=copy(controls.value)
  replace({...copy(s),id:createClientUuid(),item:(s.item.trim()||'方案').slice(0,74)+' · 副本'})
  dirty.value=true
  message.value='已复制参数，原方案已加入本次对比。'
}
function applyOptimization(){
  const changes=confirmedChanges()
  if(!changes)return
  for(const {axis:key,after} of changes){
    Object.assign(controls.value[key],{autoSpeed:false,autoAccel:false,time:null})
    Object.assign(study.value.axes[key],after)
  }
  message.value='已应用工况建议，校核结果已更新。'
}
function applyCombination(){
  const combination=confirmedCombination()
  if(!combination)return
  for(const {axis:key,after} of combination.axes){
    Object.assign(controls.value[key],{autoSpeed:false,autoAccel:false,time:null})
    const {speed,accel,decel,motor,gear}=after
    const current=study.value.axes[key]
    Object.assign(current,{speed,accel,decel})
    if(motor)current.motor=copy(motor)
    if(gear!==undefined)current.gear=copy(gear)
  }
  message.value='已更新对应轴的电机、减速比和工况。'
}
function applyRatio(key:Axis,ratio:number){
  const gear=study.value.axes[key].gear
  if(!gear||gear.params.ratio!=null||confirmedRatio(key,ratio)==null)return
  gear.params.ratio=ratio
  message.value='已采用 '+key+' 轴减速比 '+ratio+'∶1。'
}
</script>
<template>
<div class="gs-root motion-root">
  <el-tabs v-model="tab" class="gs-tabs" aria-label="运动选型页签" :inert="busy">
    <el-tab-pane label="记录查询" name="history"/><el-tab-pane label="参数录入" name="input"/>
    <el-tab-pane label="动态仿真" name="simulation"/>
    <el-tab-pane label="方案对比" name="compare"/><el-tab-pane label="分析报告" name="report"/>
  </el-tabs>
  <header v-if="tab!=='history'" class="gs-toolbar" :inert="busy">
    <div class="gs-line">
      <button class="pdm-secondary-action" @click="reset(true)">载入示例</button>
      <button class="pdm-secondary-action" :disabled="!!validation" @click="duplicate">复制方案</button>
      <button class="pdm-secondary-action" :disabled="!!validation" @click="remember">加入对比</button>
      <button type="button" class="pdm-secondary-action" :disabled="!scope||!result" @click="setDefault"
        title="按当前账号和公司保存到本机，包含运动参数与动作序列">设为默认</button>
      <small>{{demand?'需求计算':'已有方案校核'}} · 工程估算</small>
    </div>
    <div class="gs-actions">
      <GageStudyDate v-model="study.date" :disabled="busy"/>
      <button class="pdm-secondary-action" :disabled="busy||!!validation" @click="print()">导出</button>
      <button class="pdm-danger-action" :disabled="busy" @click="reset()">清空</button>
      <button data-pdm-primary :disabled="busy||!!validation||!!saved" @click="save()">{{saved?'已保存':'保存'}}</button>
    </div>
  </header>
  <p v-if="message" class="gs-msg" role="status">{{message}}</p>
  <GageHistory v-if="tab==='history'" :token="token" :active="active" :route="route" study-name="运动选型" record-prefix="MS" :inert="busy" @create="newScheme" @open="openRecord"/>
  <div v-else ref="body" class="gs-body" :inert="busy&&!printing">
    <p v-if="validation&&tab!=='input'&&tab!=='simulation'" role="alert">{{validation}}</p>
    <div v-if="tab==='input'||sim" class="gs-stack ms-work" :class="{'ms-simulation':sim}">
      <StudyProjectInfo v-if="!sim" class="ms-project" :study="study" :projects="projects"/>
      <div v-else class="gs-line ms-simulation-head"><b>{{study.item}}</b><small>{{study.mode}} · {{study.drive}} · {{study.profile}}</small>
        <button class="pdm-secondary-action" @click="tab='input'">修改参数</button>
      </div>
      <div :class="sim?'gs-stack':'ms-columns'">
        <MotionForm v-if="!sim" :guide="guide" :study="study" :axis="axis" :control="controls[axis]" :advice="advice[axis]" :output="output" :library="library" :storage-key="storageKey" @library="library=$event" @mode="modes.change(study,$event)" @gear="modes.toggleGear(study,axis)" @select="axis=$event"/>
        <div class="gs-stack ms-output">
          <MotionPlayer v-if="canShowMechanism" ref="player" :study="study" :result="result" :axis="axis"
            :expanded="sim" :active="active&&!busy" @select="axis=$event" @expand="tab='simulation'">
            <template v-if="sim&&result" #summary>
              <MotionFit :guide="guide" :controls="controls" :study="study" :result="result"/>
            </template>
          </MotionPlayer>
          <MotionFit v-if="result&&!sim" :guide="guide" :controls="controls" :study="study" :result="result"/>
          <MotionGearRatios v-else-if="ratioAxes.length&&!sim" :comparison="ratioComparison" :running="optimizing"
            :error="optimizationError" @apply="applyRatio"/>
          <section v-else-if="!result" class="gs-panel"><p role="alert">{{validation}}</p></section>
          <MotionOptimizer v-if="!sim&&optimizationResult" :preview="optimizationPreview" :running="optimizing" :error="optimizationError"
            @apply="applyOptimization" @combine="applyCombination"/>
        </div>
      </div>
    </div>
    <section v-if="tab==='compare'" class="gs-panel">
      <div class="gs-line"><h3>方案对比 · {{baselines.length}} / 3 组参照</h3><button class="pdm-secondary-action" @click="tab='input'">修改参数</button></div>
      <p>本次对比只在页面保留。保存和导出针对当前方案，需求计算列出单台扭矩下限，已有方案列出所选型号。</p>
      <div class="gs-scroll"><table aria-label="运动方案对比" style="min-width:840px">
        <thead><tr><th>方案</th><th>机构</th><th>节拍 s</th><th>成本 元</th><th>轴</th><th>传动参数或部件型号</th><th>行程 mm</th><th>移动 kg</th><th>峰值扭矩需求</th><th>状态</th></tr></thead>
        <tbody v-for="({study:s,result:r},i) in comparisons" :key="i">
          <tr v-for="(k,j) in r.axes" :key="k">
            <template v-if="!j"><th :rowspan="r.axes.length">{{s.item}}
              <button v-if="!result||i" class="pdm-text-action" @click="baselines=baselines.filter((_,n)=>n!==i+(result?-1:0))">移除</button><b v-else>（当前）</b>
            </th><td :rowspan="r.axes.length">{{s.mode}} · {{s.drive}}</td><td :rowspan="r.axes.length">{{fmt(r.cycle,3)}}</td><td :rowspan="r.axes.length">{{isDemand(s)?'—':r.cost??'待补'}}</td></template>
            <td>{{k}}</td><td>{{isDemand(s)?transmissionText(s.axes[k]):[s.axes[k].motor,s.axes[k].gear,s.axes[k].actuator].map(titleOf).join(' / ')}}</td><td>{{s.axes[k].stroke}}</td>
            <td>{{fmt(r.byAxis[k].mass)}}</td><td>{{peakRequirement(s,r,k)}}</td>
            <td v-if="!j" :rowspan="r.axes.length">{{isDemand(s)&&!cycleExceedsTarget(r.cycle,s.target)?'需求计算':machineCheckVerdict(s,r)}}</td>
          </tr>
        </tbody>
      </table></div>
    </section>
    <Teleport v-if="(tab==='report'||printing)&&result&&!validation" to="body" :disabled="!printing">
      <div ref="printRoot" class="gs-report" :class="{'cycle-time-print print-root':printing}">
        <MotionResults :guide="guide" :study="study" :result="result" :report="printing||tab==='report'" :printing="printing" :document-number="saved?'MS-'+saved.id.toUpperCase():'未保存'"/>
      </div>
    </Teleport>
  </div>
</div>
</template>
<style scoped>
.motion-root .gs-toolbar{display:flex;justify-content:space-between;align-items:center;flex-wrap:wrap;gap:8px}
.motion-root .gs-toolbar>.gs-line{flex-wrap:wrap;min-width:0}
.motion-root .gs-actions{margin-left:auto;flex-wrap:wrap}
.motion-root :deep(small){font-size:var(--pdm-font-size-caption);color:var(--pdm-text-soft);font-weight:400}
.motion-root .gs-body{container-type:size}
.motion-root :deep(.gs-scroll){overflow:auto}
.ms-work{padding:2px 4px 10px;gap:7px}
.ms-work :deep(.gs-panel){padding:8px 12px;gap:5px}
.ms-work :deep(.gs-stack){gap:7px}
.ms-simulation-head{padding:0 12px;min-height:28px}
.ms-simulation-head button{margin-left:auto}
.ms-columns{display:grid;grid-template-columns:minmax(500px,48fr) minmax(0,52fr);gap:10px;align-items:start}
.ms-columns :deep(.gs-fields){grid-template-columns:repeat(auto-fit,minmax(min(175px,100%),1fr));gap:4px 8px}
.ms-columns :deep(.ms-motion .gs-fields){grid-template-columns:repeat(auto-fit,minmax(min(138px,100%),1fr))}
.ms-columns :deep(.ms-unit-motor .gs-fields){grid-template-columns:repeat(auto-fit,minmax(min(134px,100%),1fr))}
.motion-root :deep(.ms-ratio .el-input__inner:focus-visible){outline:none}
.ms-columns :deep(.gs-fields label){white-space:nowrap}
.ms-columns :deep(.ms-needs){color:var(--pdm-orange)}
.ms-columns :deep(.ms-needs input){color:var(--pdm-text)}
.ms-columns :deep(.ms-required){color:var(--pdm-danger)}
.ms-columns :deep(.gs-fields input),.ms-columns :deep(.gs-fields .el-select){min-width:0;flex:1}
.motion-root :deep(.ms-source),.motion-root :deep(td){overflow-wrap:anywhere}
.motion-root :deep(summary),.motion-root :deep(.ms-sum){color:var(--pdm-theme-accent);cursor:pointer}
.motion-root :deep(summary){margin-bottom:5px}
.ms-work :deep(summary){margin-bottom:1px}
.motion-root :deep(.pdm-secondary-action[aria-pressed=true]){background:color-mix(in srgb,var(--pdm-theme-accent) 10%,var(--pdm-surface));color:var(--pdm-theme-accent);font-weight:600}
@container(min-width:1051px){.ms-columns .ms-output{position:sticky;top:4px;max-height:calc(100cqh - 14px);overflow:auto;padding:3px 5px 12px}}
@container(max-width:1050px){.ms-columns{grid-template-columns:minmax(0,1fr)}}
</style>
