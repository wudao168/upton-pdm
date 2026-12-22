<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { fmt,isLimitFailure,type AxisResult } from '../designTools/motion'
import type { EntryGroup } from '../designTools/motionEntry'
import type { Product } from '../designTools/motionCatalog'
import { screwGeometry,screwSpanAllowance } from '../designTools/motionScrewSpecs'
import { screwReferenceNote,screwChecks,screwFields,screwLabels,screwSupports,supportOf,type ScrewField } from '../designTools/motionScrew'

const props=defineProps<{product:Product;stroke:number;needs?:EntryGroup;output?:AxisResult;editable?:boolean}>()
const emit=defineEmits<{edit:[]}>()
const params=computed(()=>props.product.params)
const geometry=computed(()=>screwGeometry(params.value,props.stroke))
const support=computed(()=>supportOf(params.value.supportType))
const limits=computed(()=>props.output?.screw)
const rows=computed(()=>props.output?screwChecks(props.output):[])
const hints={supportSpan:'有效跨距',compressionSpan:'同丝杠长度',rootDiameter:'按样本填写'}
const blank=ref<ScrewField>()
watch(params,()=>{blank.value=undefined})
const resets={supportSpan:'恢复推荐长度',rootDiameter:'恢复推荐底径'}
function inputValue(key:Exclude<ScrewField,'supportType'>) {
  if(blank.value===key) return ''
  return key==='compressionSpan'?params.value[key]:geometry.value[key]
}
function input(key:ScrewField,event:Event) {
  const n=(event.target as HTMLInputElement).valueAsNumber
  // 允许先清空再输入，失焦仍为空时显示随工况重算的推荐值。
  blank.value=Number.isNaN(n)?key:undefined
  change(key,Number.isNaN(n)?undefined:n)
}
function change(key:ScrewField,value?:number) {
  if (value==null) delete params.value[key]
  else params.value[key]=value
  emit('edit')
}
</script>

<template>
  <div class="ms-screw">
    <template v-if="editable">
      <div class="gs-fields">
        <div v-for="key in screwFields" :key="key" class="ms-size">
          <label :data-ms-field="key" :class="{'ms-needs':needs?.[key]&&!needs[key]?.reference,'ms-auto-ref':needs?.[key]?.reference}"><span v-if="needs?.[key]&&!needs[key]?.reference">手填</span>{{screwLabels[key]}}
            <el-select v-if="key==='supportType'" :aria-label="screwLabels[key]" :model-value="support?.id"
              @change="change(key,$event)">
              <el-option v-for="item in screwSupports" :key="item.id" :label="item.label" :value="item.id"/>
            </el-select>
            <input v-else type="number" step="any" min="0.01" max="1000000" :aria-label="screwLabels[key]"
              :placeholder="hints[key]" :value="inputValue(key)" @input="input(key,$event)" @blur="blank=undefined">
          </label>
          <template v-if="key==='supportSpan'||key==='rootDiameter'">
            <button v-if="params[key]!=null" class="pdm-text-action" :aria-label="resets[key]"
              :title="resets[key]" @click="change(key)">恢复</button>
            <small v-else-if="geometry[key]!=null">{{key==='rootDiameter'?'参考':'推荐'}}</small>
          </template>
        </div>
      </div>
      <small>长度按有效行程＋{{screwSpanAllowance}} mm 预估。可直接修改底径和长度，清空后恢复自动推荐。</small>
      <small v-if="params.rootDiameter==null && params.shaft && params.lead && !geometry.sample" class="ms-warning">此规格暂无参考底径，请按型号样本填写。</small>
    </template>
    <small v-else>{{support?.label}} · 丝杠长度 {{geometry.supportSpan??'待填'}} mm{{geometry.autoLength?'（推荐）':''}} · 受压长度 {{geometry.compressionSpan??'待填'}} mm · 螺纹底径 {{geometry.rootDiameter??'待填'}} mm{{geometry.rootSource?'（参考）':''}}</small>
    <template v-if="limits">
      <small v-if="limits.estimated" class="ms-warning">{{screwReferenceNote(limits)}}</small>
      <div class="gs-scroll">
        <table aria-label="丝杠轴身校核" data-pdm-column-layout="custom">
          <thead><tr><th>轴身校核</th><th>工况需求</th><th>许用值</th><th>结论</th></tr></thead>
          <tbody><tr v-for="row in rows" :key="row.label">
            <th>{{row.label}}</th><td>{{row.need}}</td><td>{{row.limit}}</td>
            <td><b :class="{'ms-warning':row.referenceBasis,'ms-over':isLimitFailure(row)}">{{isLimitFailure(row)?'未通过':row.state==='超限'?'参考不足':row.state==='满足'?'通过':'参考'}}</b></td>
          </tr></tbody>
        </table>
      </div>
      <small>临界转速 {{fmt(limits.criticalRpm)}} rpm，按 80% 校核。抗屈曲 {{fmt(limits.buckling)}} N，拉压 {{fmt(limits.stressLimit)}} N，取较小值。</small>
      <small v-if="limits.minimumRoot>0">本工况所需底径 ≥ <b>{{fmt(Math.ceil(limits.minimumRoot*100)/100)}} mm</b>。单列峰值力按受压计，已含方案安全系数。</small>
      <component :is="editable?'details':'div'">
        <summary v-if="editable">计算依据与适用范围</summary>
        <small>丝杠长度取最大支撑跨距，固定－自由取悬伸长度。受压长度留空时沿用丝杠长度。自动底径仅供同规格试算，请按实际系列复核。</small>
        <small>实心钢制丝杠按上银 M29～M32 估算，屈曲载荷取 50%。轴身拉压按 THK 式（6）的 147 MPa 估算。请另核型号限速、螺母与支撑轴承的承载能力。</small>
      </component>
    </template>
    <small v-else-if="!geometry.supportSpan||!(params.shaft||params.rootDiameter)">请选择丝杠直径和导程或填写螺纹底径，并核对丝杠长度。</small>
  </div>
</template>

<style scoped>
.ms-screw{display:grid;grid-template-columns:minmax(0,1fr);gap:6px;break-inside:avoid}
.ms-size{display:flex;align-items:center;min-width:0;gap:4px}
.ms-size label{display:flex;flex:1;align-items:center;gap:6px;min-width:0}
.ms-size .pdm-text-action,.ms-size>small{width:32px;min-width:32px;padding:0;text-align:center;color:var(--pdm-theme-accent);font-size:var(--pdm-font-size-caption)}
.ms-screw small{line-height:1.55}
.ms-screw .ms-warning{color:var(--pdm-orange)}
.ms-screw .ms-over{color:var(--pdm-danger)}
.ms-screw table{width:100%}
.ms-screw th,.ms-screw td{padding:4px 2px;white-space:normal}
</style>
