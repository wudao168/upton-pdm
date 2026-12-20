<script lang="ts">
import type { MotionStudy } from '../designTools/motion'
import type { Product } from '../designTools/motionCatalog'
// 暂时查看仿真、报告后，仍能切回同一方案中刚才填写的传动件。
const previousDrive=new WeakMap<MotionStudy, Map<string,Product>>()
</script>
<script setup lang="ts">
import { computed } from 'vue'
import { activeAxes,changeStroke,drives,fmt,isDual,makeSteps,modes,profiles,setMode,startOf,
  type Axis,type AxisResult } from '../designTools/motion'
import { basicFields,dualFields,forceFields,loadFields,otherFields,transmission,unitLabels } from '../designTools/motionFields'
import { assumedUnit,calculationLabel,demandFields,isDemand,manualUnit } from '../designTools/motionDemand'
import { fieldPrompt, referenceText, referenceWarning, type EntryField, type EntryGuide } from '../designTools/motionEntry'
import type { AxisControl } from '../designTools/motionVerification'
import type { MotionAdvice } from '../designTools/motionAdvice'
import MotionTimeInput from './MotionTimeInput.vue'
import MotionScrew from './MotionScrew.vue'
import MotionProducts from './MotionProducts.vue'
import MotionSpecInput from './MotionSpecInput.vue'

const props=defineProps<{study:MotionStudy;axis:Axis;guide?:EntryGuide;control:AxisControl;advice?:MotionAdvice;output?:AxisResult;library:Product[];storageKey:string}>()
const emit=defineEmits<{select:[key:Axis];locate:[field:EntryField];mode:[demand:boolean];gear:[];library:[data:Product[]]}>()
const s=computed(()=>props.study),axes=computed(()=>activeAxes(s.value)),a=computed(()=>s.value.axes[props.axis])
const driveList=computed(()=>drives.slice(s.value.mode==='双列同步轴'?2:1))
const demand=computed(()=>isDemand(s.value))
const mainLoads=computed(()=>[...loadFields.filter(([key])=>key!=='safety'),...dualFields(s.value)
  .filter(([key])=>key==='offset'||key==='span'||key==='angle')])
const advancedLoads=computed(()=>[...loadFields.filter(([key])=>key==='safety'),...otherFields,...dualFields(s.value)
  .filter(([key])=>key!=='offset'&&key!=='span'&&key!=='angle')])
const missing=computed(()=>props.guide?.all.filter(f=>f.axis===props.axis)??[])
const manual=computed(()=>missing.value.filter(f=>!f.reference))
const auto=computed(()=>missing.value.filter(f=>f.reference))
const estimates=computed(()=>auto.value.filter(f=>!f.reference?.confirmable))
const referenceName=(f:EntryField)=>f.key==='regen'?'驱动器回馈容量':unitLabels[f.unit]+f.title.split(' ')[0]
const estimateName=(f:EntryField)=>f.key==='regen'?'周期回馈':f.title.split(' ')[0]
function confirmReference(field:EntryField){
  const ref=field.reference,p=a.value[field.unit]
  if(!ref?.confirmable || !p || p.params[field.key]!=null || field.axis!==props.axis)return
  if(!window.confirm(field.label+'　'+ref.value+'（'+ref.basis+'）\n'+ref.detail+'。\n已与实物资料核对一致？确认后将固定为实值，清空可恢复自动参考。'))return
  p.params[field.key]=ref.value
  if(!p.source.startsWith('手动'))p.source=('手动修改 · '+p.source).slice(0,1000)
}
const fields=computed(()=>demandFields(a.value))
function modeChange(mode:MotionStudy['mode']){
  const study=s.value
  const standard=[false,true].some(p=>JSON.stringify(study.steps)===JSON.stringify(makeSteps(study,p)))
  setMode(study,mode)
  if(standard)study.steps=makeSteps(study,true)
  emit('mode',demand.value)
  emit('select',activeAxes(study)[0])
}
function transmissionChange(kind:'belt'|'screw'){
  if(a.value.kind===kind)return
  const cache=previousDrive.get(s.value)??new Map<string,Product>()
  previousDrive.set(s.value,cache)
  const key=s.value.method+props.axis
  cache.set(key+a.value.kind,a.value.actuator)
  a.value.kind=kind
  const p=assumedUnit(kind)
  a.value.actuator=cache.get(key+kind)??(demand.value?p:manualUnit(p))
}
function updateOptional(p:Product,key:'shaft'|'lead'|'ratio',value?:number){
  if(value==null || Number.isNaN(value)) delete p.params[key]
  else p.params[key]=value
}
function loadSequence(pick:boolean){
  if(!window.confirm('将当前动作替换为'+(pick?'取放循环':'往返循环')+'？'))return
  s.value.steps=makeSteps(s.value,pick)
}
function add(){
  const rows=s.value.steps
  rows.push({name:'动作 '+(rows.length+1),loaded:rows.at(-1)?.loaded??true,wait:.2,target:{...(rows.at(-1)?.target??startOf(s.value))}})
}
function move(i:number,delta:number){
  const rows=s.value.steps
  rows.splice(i+delta,0,...rows.splice(i,1))
}
</script>

<template>
<div class="gs-stack ms-form">
  <section class="gs-panel ms-motion">
    <div class="gs-line"><h3>运动需求</h3><small>{{axes.join(' / ')}} 轴</small></div>
    <div class="gs-fields">
      <label>组合形式<el-select aria-label="组合形式" :model-value="s.mode" @change="modeChange"><el-option v-for="m in modes" :key="m" :value="m"/></el-select></label>
      <label v-if="isDual(s)">X 轴驱动<el-select aria-label="X 轴驱动" v-model="s.drive"><el-option v-for="d in driveList" :key="d" :value="d"/></el-select></label>
      <label v-for="[key,label] in mainLoads" :key="key">{{label}}
        <input type="number" step="any" :aria-label="label" v-model.number="s[key]">
      </label>
    </div>
    <small v-if="isDual(s)">跨距为两列中心距。重心偏移按横轴居中时填写，沿 Y 正向为正。{{s.drive==='机械联动'?'同步轴上限填 0 时标记待核实。':''}}</small>
    <details>
      <summary>计算设置与备注</summary>
      <div class="gs-fields">
        <label>计算方式<el-select aria-label="计算方式" :model-value="calculationLabel(s)" @change="emit('mode',$event==='需求计算')">
          <el-option value="已有方案校核"/><el-option value="需求计算"/>
        </el-select></label>
        <label>速度曲线<el-select aria-label="速度曲线" v-model="s.profile"><el-option v-for="p in profiles" :key="p" :value="p"/></el-select></label>
        <label v-for="[key,label] in advancedLoads" :key="key">{{label}}
          <input type="number" step="any" :aria-label="label" v-model.number="s[key]">
        </label>
      </div>
      <textarea v-model="s.notes" aria-label="选型备注" maxlength="1000" placeholder="选型备注、现场工况或补充说明"/>
    </details>
  </section>
  <section class="gs-panel ms-sequence">
    <div class="gs-line"><h3>动作序列 · {{s.steps.length}} 步</h3>
      <button class="pdm-secondary-action" @click="loadSequence(false)">往返循环</button>
      <button v-if="axes.includes('Z')&&axes.length>1" class="pdm-secondary-action" @click="loadSequence(true)">取放循环</button>
      <button data-pdm-primary :disabled="s.steps.length>=60" @click="add">添加动作</button>
    </div>
    <small title="X、Y 从 0 起，Z 从行程上端起。带载包含工件，空载保留夹具。">绝对目标位置（mm），各轴到齐后停留。</small>
    <div class="gs-scroll ms-action-table"><table aria-label="运动动作序列" data-pdm-column-layout="custom" data-pdm-min-width="365" style="min-width:365px">
      <thead><tr><th style="width:24%">动作</th><th v-for="k in axes" :key="k">{{k}}</th><th>带载</th><th>停留 s</th><th style="width:94px">操作</th></tr></thead>
      <tbody><tr v-for="(step,i) in s.steps" :key="i">
        <td><input :aria-label="'动作名称 '+(i+1)" maxlength="80" v-model="step.name"></td>
        <td v-for="k in axes" :key="k"><input type="number" step="any" :aria-label="k+' 目标 '+(i+1)" v-model.number="step.target[k]"></td>
        <td><input type="checkbox" :aria-label="'带载 '+(i+1)" v-model="step.loaded" style="width:15px"></td>
        <td><input type="number" step="any" :aria-label="'停留时间 '+(i+1)" v-model.number="step.wait"></td>
        <td class="ms-step-controls"><button class="pdm-text-action" :aria-label="'上移 '+(i+1)" :disabled="!i" @click="move(i,-1)">↑</button>
          <button class="pdm-text-action" :aria-label="'下移 '+(i+1)" :disabled="i===s.steps.length-1" @click="move(i,1)">↓</button>
          <button class="pdm-text-action is-danger" :aria-label="'删除动作 '+(i+1)" :disabled="s.steps.length===1" @click="s.steps.splice(i,1)">×</button></td>
      </tr></tbody>
    </table></div>
  </section>
  <section class="gs-panel ms-axis-panel">
    <div class="gs-line ms-axis-bar"><h3>{{axis}} 轴参数</h3>
      <button v-for="k in axes" :key="k" :class="{'pdm-secondary-action':k!==axis}" :data-pdm-primary="k===axis?'':undefined" :aria-pressed="k===axis" @click="emit('select',k)">{{k}} 轴</button>
    </div>
    <div class="gs-fields">
      <label>传动方式<el-select aria-label="传动方式" :model-value="a.kind" @change="transmissionChange">
        <el-option v-for="(name,key) in transmission" :key="key" :label="name" :value="key"/>
      </el-select></label>
      <label v-for="[key,label] in basicFields.filter(([key])=>!['speed','accel','decel'].includes(key))" :key="axis+key">{{label}}
        <input v-if="key==='stroke'" type="number" step="any" :aria-label="label" :value="a.stroke"
          @change="changeStroke(s,axis,($event.target as HTMLInputElement).valueAsNumber)">
        <input v-else type="number" step="any" :aria-label="label" v-model.number="a[key]">
      </label>
    </div>
    <MotionTimeInput :study="s" :axis="axis" :control="control" :advice="advice"/>
    <details><summary>载荷与阻力　<span v-if="output" class="ms-sum">最大移动质量 {{fmt(output.mass)}} kg</span></summary>
      <small>本级附加质量只填横梁、连接板等额外移动件。下游组件、滑台、夹具与工件自动累计。</small>
      <small v-if="output">附加 {{fmt(output.structure)}} ＋ 滑台 {{fmt(output.slide)}} ＋ 下游 {{fmt(output.upper)}} ＋ 末端 {{fmt(s.tool+(s.steps.some(r=>r.loaded)?s.payload:0))}} kg</small>
      <div class="gs-fields">
        <label v-for="[key,label] in forceFields" :key="key">{{label}}<input type="number" step="any" v-model.number="a[key]" :aria-label="label"></label>
      </div>
      <small>正向阻力按恒定反向外力处理。径向力与轴向力为减速机输出端外加载荷。</small>
    </details>
    <template v-if="!demand">
      <div class="ms-part-list">
        <MotionProducts v-for="unit in (['actuator','gear','motor'] as const)" :key="axis+unit" :unit="unit" :axis="a"
          :needs="guide?.fields[axis][unit]" :output="output" :library="library" :storage-key="storageKey" @library="emit('library',$event)"/>
      </div>
      <details v-if="missing.length" class="ms-guide">
        <summary>{{axis}} 轴参考与部件资料</summary>
        <div v-if="manual.length" class="ms-manual">
          <b>{{output?'可补录的样本数据':'计算必填'}}</b>
          <button v-for="f in manual" :key="f.label" class="pdm-text-action" :title="fieldPrompt(f)+' · '+f.hint"
            :aria-label="'定位'+f.label" @click="emit('locate',f)">{{referenceName(f)}}</button>
        </div>
        <div v-if="!output">请先补齐计算必填项，再查看各部件的校核要求。</div>
        <template v-else>
          <div v-if="estimates.length" class="ms-estimate" aria-label="自动估算，可选填实值">
            <b>自动估算</b>
            <button v-for="f in estimates" :key="f.label" class="pdm-text-action" :title="fieldPrompt(f)"
              :aria-label="'定位'+f.label" @click="emit('locate',f)">{{estimateName(f)}} {{referenceText(f,true)}}</button>
          </div>
          <small v-if="manual.length">有样本或装配图时可补录。≥、≤ 表示本工况要求。</small>
          <details v-if="auto.length" class="ms-references" :key="axis">
            <summary>自动参考 {{auto.length}} 项 · 查看依据与核对</summary>
            <small>参考随参数变化。可采用的项目请先核对资料，自动估算项目可以留空或填入实际限值。</small>
            <div class="gs-scroll">
              <table aria-label="自动参考参数" data-pdm-min-width="470" data-pdm-column-layout="custom">
                <thead><tr><th>参数</th><th>参考值</th><th>依据</th><th>实值</th></tr></thead>
                <tbody><tr v-for="f in auto" :key="f.label">
                  <td><button class="pdm-text-action" @click="emit('locate',f)">{{f.title}}</button></td>
                  <td><b :class="{'ms-caution':f.reference?.insufficient}">{{f.reference?.value}}</b></td>
                  <td>{{f.reference?.basis}}<small>{{f.reference?.detail}}</small></td>
                  <td><button v-if="f.reference?.confirmable" class="pdm-text-action" :aria-label="'核对采用'+f.label" @click="confirmReference(f)">核对采用</button>
                    <button v-else class="pdm-text-action" @click="emit('locate',f)">选填实值</button></td>
                </tr></tbody>
              </table>
            </div>
          </details>
          <div v-for="f in auto.filter(f=>f.reference?.insufficient)" :key="f.label" class="ms-caution">
            {{referenceWarning(f)}}请核对实际型号。
          </div>
        </template>
      </details>
    </template>
    <section v-else class="gs-stack">
      <div class="gs-line"><h3>{{axis}} 轴传动参数</h3>
        <label><input type="checkbox" :checked="!a.gear" @change="emit('gear')">电机直连</label>
      </div>
      <div class="gs-fields">
        <label v-for="{p,field,label} in fields.filter(f=>['shaft','lead','pitch','teeth','ratio'].includes(f.field))" :key="axis+label">{{label}}
          <MotionSpecInput v-if="field==='ratio'||(p.kind==='screw'&&(field==='shaft'||field==='lead'))"
            :field="field" :shaft="p.params.shaft" :value="p.params[field]" :label="label"
            :placeholder="field==='ratio'?'留空自动试算':undefined"
            @update="updateOptional(p,field,$event)"/>
          <input v-else type="number" :step="field==='teeth'?1:'any'" min="0" :max="field==='efficiency'?1:undefined"
            :aria-label="label" v-model.number="p.params[field]">
        </label>
      </div>
      <details><summary>计算依据与补充参数</summary>
        <MotionScrew v-if="a.kind==='screw'" :key="axis" :product="a.actuator" :stroke="a.stroke" :output="output" editable/>
        <div class="gs-fields">
          <label v-for="{p,field,label} in fields.filter(f=>!['shaft','lead','pitch','teeth','ratio'].includes(f.field))" :key="axis+label">{{label}}
            <input type="number" step="any" min="0" :aria-label="label" v-model.number="p.params[field]">
          </label>
        </div>
        <small>均按单件填写。传动总质量含滑台，减速机惯量折算到输入端。确定部件后请用实值复算。</small>
      </details>
    </section>
  </section>
</div>
</template>

<style scoped>
.ms-axis-panel{container-type:inline-size}
.ms-part-list{display:grid;gap:4px 10px}
.ms-part-list :deep(.ms-unit){padding-top:4px;gap:4px 12px}
.ms-action-table{max-height:214px}
.ms-action-table th{position:sticky;top:0;z-index:1}
.ms-step-controls{white-space:nowrap}
.ms-step-controls .pdm-text-action{width:22px;min-width:22px;height:24px;padding:0}
.ms-sequence h3{margin-right:auto}
.ms-sequence .gs-line{gap:4px;flex-wrap:wrap}
@container(min-width:570px){
  .ms-part-list{grid-template-columns:minmax(0,1.1fr) minmax(0,1fr)}
  .ms-part-list :deep(.ms-unit-motor){grid-column:1/-1}
}
@media(min-width:1460px){
  .ms-form{grid-template-columns:minmax(0,.89fr) minmax(0,1.11fr);align-items:start}
  .ms-motion{grid-area:1 / 1}
  .ms-sequence{grid-area:1 / 2}
  .ms-axis-panel{grid-area:2 / 1 / 3 / 3}
}
.ms-guide{font-size:var(--pdm-font-size-caption);line-height:1.7;color:var(--pdm-text-soft);min-width:0}
.ms-guide b{color:var(--pdm-text)}
.ms-guide .ms-caution,.ms-manual b,.ms-estimate b{color:var(--pdm-orange)}
.ms-manual,.ms-estimate{display:flex;flex-wrap:wrap;align-items:center;gap:0 12px}
.ms-guide .pdm-text-action{min-width:0;width:auto;padding:0;height:auto;color:var(--pdm-theme-accent);font-size:inherit;white-space:normal}
.ms-manual .pdm-text-action,.ms-estimate .pdm-text-action{color:var(--pdm-orange);text-decoration:underline;text-underline-offset:3px}
.ms-manual .pdm-text-action:hover,.ms-estimate .pdm-text-action:hover{color:var(--pdm-text)}
.ms-references{margin-top:4px;min-width:0}
.ms-references table{min-width:470px;width:100%;table-layout:fixed}
.ms-references th:nth-child(3){width:42%}
.ms-references td{white-space:normal;line-height:1.4;padding:5px 3px;overflow-wrap:anywhere}
.ms-references small{display:block}
</style>
