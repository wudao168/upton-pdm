<script lang="ts">
import { motorPresetGroups } from '../designTools/motionPresets'
import type {AxisInput,AxisResult} from '../designTools/motion'
import type {Product} from '../designTools/motionCatalog'
// 仅本次方案内保留，切换轴、查看仿真或暂时改为直连都不会丢失原减速机。
const disconnected=new WeakMap<AxisInput,Product>()
const motorPresets=motorPresetGroups.flatMap(group=>group.options)
const presetProducts=motorPresets.map(item=>item.product)
</script>
<script setup lang="ts">
import { computed,ref,toRef,watch } from 'vue'
import { fieldPrompt,referenceText,missingPresetValues,type EntryGroup } from '../designTools/motionEntry'
import { isScrewField } from '../designTools/motionScrew'
import MotionScrew from './MotionScrew.vue'
import MotionSpecInput from './MotionSpecInput.vue'
import { catalog,type Kind,type Param } from '../designTools/motionCatalog'
import { copy,type UnitKey } from '../designTools/motion'
import { leadOf } from '../designTools/motionSizing'
import { brandOptions,parameterIssue,paramLabel,paramsOf,transmission,unitLabels,validProduct } from '../designTools/motionFields'
const props=defineProps<{axis:AxisInput;needs?:EntryGroup;output?:AxisResult;unit:UnitKey;library:Product[];storageKey:string}>()
const emit=defineEmits<{library:[products:Product[]]}>()
const unit=toRef(props,'unit'),msg=ref('')
const kind=computed<Kind>(()=>unit.value==='actuator'?props.axis.kind:unit.value as 'gear'|'motor')
const part=computed(()=>props.axis[unit.value])
const label=computed(()=>kind.value==='screw'||kind.value==='belt'?transmission[kind.value]:unitLabels[unit.value])
const primary:Record<Kind,Param[]>={
  screw:['shaft','lead'],
  belt:['pitch','teeth'],
  motor:['power','rated','peak','ratedRpm','rpm'],
  gear:['ratio']
}
const preset=computed(()=>motorPresets.find(({product:p})=>
  p.brand===part.value?.brand && p.model===part.value?.model && p.source===part.value?.source))
function placeholder(key:Param){
  const f=props.needs?.[key]
  return f?.reference?referenceText(f):f?.required?'必填':'选填'
}
function fieldTitle(key:Param){
  const f=props.needs?.[key]
  return f?fieldPrompt(f)+'。'+f.hint:undefined
}
const available=computed(()=>part.value && missingPresetValues(part.value,presetProducts))
function fillPreset(){
  const p=part.value,data=available.value
  if(!p||!data)return
  for(const key of data.keys)p.params[key]=data.preset.params[key]
  p.source=('手动保留已填值，缺项补自'+data.preset.source+' 原来源为'+p.source).slice(0,1000)
  msg.value=''
}
function applyMotor(model:string){
  const entry=motorPresets.find(o=>o.product.model===model)
  if(entry){
    set(copy(entry.product))
    manual.value=false
  }
}
const fields=computed(()=>{
  const p=part.value
  if(!p)return []
  const main=p.kind==='belt'&&p.params.lead!=null&&!(p.params.pitch&&p.params.teeth)
    ? [...primary.belt,'lead' as const] : primary[p.kind]
  return [{title:'',keys:main},{title:'计算依据与补充参数',keys:paramsOf(p).filter(key=>!main.includes(key)&&!isScrewField(key))}]
})
const pool=computed(()=>[...props.library,...catalog].filter(p=>p.kind===kind.value))
const choices=computed(()=>brandOptions([kind.value],pool.value,part.value?.brand))
const models=computed(()=>{
  const selected=new Map<string,Product>()
  for(const p of pool.value)if(p.brand===part.value?.brand&&!selected.has(p.model))selected.set(p.model,p)
  return [...selected.values()]
})
const manual=ref(false),showLibrary=ref(false)
function blank(brand=''):Product{
  return {kind:kind.value,brand,series:'',model:'',source:'手动填写',params:{}}
}
function customize(){
  manual.value=!manual.value
  msg.value=''
}
function set(p:Product|null){
  const a=props.axis
  if(unit.value==='gear')a.gear=p
  else if(p)a[unit.value]=p
  msg.value=''
}
function toggleDirect(){
  manual.value=false
  const a=props.axis
  if(a.gear){
    disconnected.set(a,a.gear)
    set(null)
  }else{
    set(disconnected.get(a)??blank())
    disconnected.delete(a)
  }
}
function chooseBrand(brand:string){
  const p=part.value
  if(!p||p.brand===brand)return
  // 录完参数再补品牌时沿用手填值。切换已有型号的品牌时清除原有规格和来源。
  if(!p.brand){
    p.brand=brand
    msg.value=''
  }else set(blank(brand))
}
function chooseModel(model:string){
  const p=models.value.find(p=>p.model===model)
  if(p)set(copy(p))
}
function edited(){
  const p=part.value
  if(p&&!p.source.startsWith('手动'))p.source=('手动修改 · '+p.source).slice(0,1000)
  msg.value=''
}
const issue=computed(()=>{
  const p=part.value
  if(!p)return ''
  const message=parameterIssue(p)
  if(message)return label.value+message
  if(p.kind==='belt'&&!p.params.lead&&!(p.params.pitch&&p.params.teeth))return '请填写每转行程，或同时填写齿距和带轮齿数。'
  if(p.kind==='screw'&&!p.params.lead)return '请填写丝杠导程。'
  return ''
})
function change(key:Param,event:Event){
  const input=event.target as HTMLInputElement
  update(key,input.value?input.valueAsNumber:undefined)
}
function update(key:Param,number?:number){
  const p=part.value
  if(!p)return
  // 改变减速比后，原型号的样本限值不适用于新候选。
  if(key==='ratio'&&p.params.ratio!==number){
    set({...blank(),params:number==null?{}:{ratio:number}})
    return
  }
  const screwSpec=p.kind==='screw'&&(key==='shaft'||key==='lead')
  const beltSpec=p.kind==='belt'&&(key==='pitch'||key==='teeth'||key==='lead')
  if((screwSpec||beltSpec)&&p.params[key]!==number){
    if(screwSpec){
      delete p.params.rootDiameter
      delete p.params.rpm
      delete p.params.dynamic
      delete p.params.buckling
    }else delete p.params.tension
    p.brand=p.series=p.model=''
    p.source='手动填写 · 使用当前传动规格，沿用安装与质量等输入估值。'
  }
  if(number==null)delete p.params[key]
  else p.params[key]=number
  if(p.kind==='belt'){
    if(key==='lead'){delete p.params.pitch;delete p.params.teeth}
    if(key==='pitch'||key==='teeth'){
      const {pitch,teeth}=p.params
      if(pitch!=null&&teeth!=null&&!parameterIssue({...p,params:{pitch,teeth}}))p.params.lead=pitch*teeth
      else delete p.params.lead
    }
  }
  edited()
}
function retain(remove=false){
  const p=part.value
  if(!p)return
  if(!p.brand||!p.model){msg.value='仅存入个人库时需要填写品牌和型号。';return}
  if(!remove&&(issue.value||!validProduct(p))){msg.value=issue.value||'请核对部件参数后再存入个人库。';return}
  const next=props.library.filter(v=>v.brand!==p.brand||v.model!==p.model||v.kind!==p.kind)
  if(!remove&&next.length>=60){msg.value='个人库已满 60 项，请先移除不用的型号。';return}
  if(next.length<props.library.length&&!confirm(remove?'移除个人库中的这个型号？已保存的报告不受影响。':'个人库已有同名型号，确认更新其参数？'))return
  if(!remove)next.unshift(copy(p))
  try{localStorage.setItem(props.storageKey,JSON.stringify(next));emit('library',next);msg.value=remove?'已从本机个人库移除。':'已存入本机个人库。'}
  catch{msg.value='浏览器无法写入个人库，请检查本机存储空间或站点设置。'}
}
const personal=computed(()=>props.library.some(v=>v.kind===kind.value&&v.brand===part.value?.brand&&v.model===part.value?.model))
watch([unit,()=>props.axis,kind],()=>{msg.value='';manual.value=false;showLibrary.value=false})
</script>
<template>
  <section class="ms-unit" :class="'ms-unit-'+unit" :aria-label="label+'参数'">
    <div class="gs-line ms-unit-head">
      <h3>{{unit==='actuator'?'已选 '+label:label}}</h3>
      <el-select v-if="unit==='motor'" filterable aria-label="电机预设" class="ms-preselect" popper-class="ms-motor-options"
        :title="preset?.label" :model-value="preset?.product.model" :placeholder="part?.model ? part.brand+' '+part.model+' · 已录入' : '选择汇川型号或手动填写'"
        @change="applyMotor">
        <el-option-group v-for="group in motorPresetGroups" :key="group.label" :label="group.label">
          <el-option v-for="o in group.options" :key="o.product.model" :value="o.product.model"
            :label="o.label"/>
        </el-option-group>
      </el-select>
      <label v-if="unit==='gear'"><input type="checkbox" aria-label="电机直连" :checked="!part" @change="toggleDirect">电机直连</label>
      <small v-if="unit==='gear'&&!part">传动比 1 ∶ 1</small>
      <small v-else-if="part?.kind==='gear'&&part.params.ratio==null">自动试算常用减速比</small>
    </div>
    <template v-if="part">
      <template v-for="group in fields" :key="kind+group.title">
        <component :is="group.title?'details':'div'">
          <summary v-if="group.title">{{group.title}}</summary>
          <small v-if="group.title&&part.source" class="ms-source">{{part.source}}</small>
          <button v-if="group.title&&available" class="pdm-text-action" @click="fillPreset">按型号补齐样本参数</button>
          <div class="gs-fields">
            <label v-for="key in group.keys" :key="key" :data-ms-field="key"
              :class="{'ms-required':needs?.[key]?.required,'ms-auto-ref':needs?.[key]?.reference,'ms-low-ref':needs?.[key]?.reference?.insufficient}"
              :title="fieldTitle(key)">{{paramLabel(part,key)}}
              <MotionSpecInput v-if="key==='ratio'||(kind==='screw'&&(key==='shaft'||key==='lead'))"
                :field="key" :value="part.params[key]" :shaft="part.params.shaft"
                :placeholder="key==='ratio'?'留空自动试算':needs?.[key]?.required?'必填 · 选或填':'选或填'"
                :label="label+paramLabel(part,key)" @update="update(key,$event)"/>
              <input v-else type="number" :step="key==='teeth'?1:'any'" :min="key==='teeth'?1:0" :max="key==='efficiency'?1:undefined"
                :aria-label="label+paramLabel(part,key)" :placeholder="placeholder(key)" :aria-description="fieldTitle(key)"
                :value="key==='lead' && kind==='belt' ? leadOf(axis) : part.params[key]" @input="change(key,$event)">
            </label>
          </div>
          <MotionScrew v-if="group.title&&kind==='screw'" :product="part" :stroke="axis.stroke" :needs="needs" :output="output" editable @edit="edited"/>
        </component>
        <small v-if="!group.title&&issue" role="status" class="ms-field-issue">{{issue}}</small>
      </template>
      <details :key="'info-'+kind" @toggle="showLibrary=($event.target as HTMLDetailsElement).open">
        <summary>品牌、型号与个人库<small v-if="!preset && (part.brand || part.model)" class="ms-source">　{{part.brand}} {{part.model}}{{part.model&&part.source.startsWith('手动修改')?' · 已修改':''}}</small></summary>
        <div v-if="showLibrary" class="gs-stack">
          <div class="gs-fields">
            <label>品牌
              <input v-if="manual" :aria-label="label+'品牌'" placeholder="输入品牌" maxlength="100" v-model.trim="part.brand" @input="edited">
              <el-select v-else filterable :aria-label="label+'品牌'" :model-value="part.brand" placeholder="选择品牌" @change="chooseBrand">
                <el-option v-for="name in choices" :key="name" :value="name"/>
              </el-select>
            </label>
            <label>型号
              <input v-if="manual||(part.brand&&!models.length)" :aria-label="label+'型号'" placeholder="输入型号" maxlength="100" v-model.trim="part.model" @input="edited">
              <el-select v-else filterable :aria-label="label+'型号'" :model-value="part.model" :disabled="!part.brand"
                :placeholder="part.brand?'选择型号':'请先选择品牌'" @change="chooseModel">
                <el-option v-for="p in models" :key="p.model+'-'+p.source" :value="p.model" :label="p.model">{{p.model}} {{library.includes(p)?'· 个人库':''}}</el-option>
              </el-select>
            </label>
            <label>系列<input v-model="part.series" :aria-label="label+'系列'" maxlength="100" @input="edited"></label>
            <button class="pdm-secondary-action" @click="customize">{{manual?'选择型号':'自定义型号'}}</button>
          </div>
          <small v-if="manual">自定义名称保留当前参数。填写品牌和型号后可存入本机个人库。</small>
          <small v-else-if="part.brand&&!models.length">该品牌暂无可选型号，请手动填写型号和参数。</small>
          <small v-else>先选品牌，再选型号带入规格。切换已有品牌会清空原规格。也可点击「自定义型号」补充名称。</small>
          <label>参数来源<input style="flex:1" :aria-label="label+'参数来源'" v-model="part.source" maxlength="1000"></label>
          <small class="ms-source">{{part.source||'请注明参数依据。'}}</small>
          <div class="gs-line"><button data-pdm-primary @click="retain()">{{personal?'更新个人库':'存入个人库'}}</button>
            <button v-if="personal" class="pdm-danger-action" @click="retain(true)">移除型号</button>
            <small role="status">{{msg||'个人库仅限本机当前账号和公司，方案会保留部件参数快照。'}}</small>
          </div>
        </div>
      </details>
    </template>
  </section>
</template>

<style scoped>
.ms-unit{display:grid;grid-template-columns:auto minmax(0,1fr);align-items:start;gap:6px 16px;padding-top:10px;margin-top:2px;border-top:1px solid var(--pdm-container-border,var(--pdm-border))}
.ms-unit> :not(details),.ms-unit>details[open],.ms-unit:has(details[open])>details{grid-column:1/-1}
.ms-unit .ms-auto-ref input::placeholder{color:var(--pdm-theme-accent);opacity:1}
.ms-unit .ms-low-ref input::placeholder{color:var(--pdm-orange)}
.ms-unit .ms-unit-head{min-height:22px;gap:6px}
.ms-unit .ms-preselect{min-width:0;width:min(81%,350px)}
.ms-unit :deep(.el-select__input:focus-visible){outline:none}
:global(.ms-motor-options .el-select-dropdown__item){font-family:var(--pdm-font-ui);font-size:var(--pdm-font-size-body);padding-inline:12px}
:global(.ms-motor-options .el-select-group__title){font-size:var(--pdm-font-size-heading);padding-inline:12px}
.ms-unit details{min-width:0}
.ms-unit details summary{font-size:var(--pdm-font-size-caption);margin:0;line-height:18px}
.ms-unit details[open] summary{margin-bottom:6px}
.ms-field-issue{color:var(--pdm-danger)}
</style>
