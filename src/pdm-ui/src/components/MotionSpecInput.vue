<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ElAutocomplete } from 'element-plus'
import { commonGearRatios } from '../designTools/motionPresets'
import { screwDiameters, screwLeads } from '../designTools/motionScrewSpecs'

const props=defineProps<{value?:number;label:string;placeholder?:string;field:'ratio'|'shaft'|'lead';shaft?:number}>()
const emit=defineEmits<{update:[value:number|undefined]}>()
const text=ref('')
// 保留尚在输入的小数点。轴、部件或型号切换时使用相应的值。
watch(()=>props.value,value=>{
  if(value==null || value!==Number(text.value)) text.value=String(value??'')
},{immediate:true})
function change(input:string|number){
  const raw=String(input)
  text.value=raw
  const n=Number(raw)
  emit('update',raw.trim() && Number.isFinite(n) ? n : undefined)
}
const choices=computed(()=>{
  const values=props.field==='ratio'?commonGearRatios:props.field==='shaft'?screwDiameters:screwLeads(props.shaft)
  return values.map(value=>({value:String(value)}))
})
function suggest(_query:string, done:(rows:{value:string}[])=>void){done(choices.value)}
</script>
<template>
  <ElAutocomplete class="ms-ratio pdm-field-action-row" :aria-label="label" :model-value="text" :placeholder="placeholder||'选或填'"
    inputmode="decimal" :debounce="0" :fetch-suggestions="suggest" :trigger-on-focus="true"
    @update:model-value="change" @blur="text=String(value??'')">
    <template #default="{item}">{{ item.value }} {{field==='ratio'?'∶ 1':'mm'}}</template>
  </ElAutocomplete>
</template>
<style scoped>
.ms-ratio{min-width:0;flex:1}
</style>
