<script setup lang="ts" generic="K extends string">
import { ref } from 'vue'
import { isTwoStagePump } from '../designTools/helium'
import { converted, units, type Plan } from '../designTools/heliumDisplay'
import type { Field } from '../designTools/heliumFields'

const props=defineProps<{study:Plan; values:Record<K,string>; rows:Field<K>[]}>()
defineEmits<{select:[key:K]}>()
const editing=ref<string>(),raw=ref('')
function input(event:Event,key:K,unit:string) {
  editing.value=key
  raw.value=(event.target as HTMLInputElement).value
  props.values[key]=converted(props.study,raw.value,unit,true)
}
</script>
<template>
  <div class="gs-fields">
    <template v-for="[key,label,unit='',enabled=true] in rows" :key="key">
      <label v-if="enabled">{{label}}
        <el-select v-if="Array.isArray(unit)" v-model="values[key]" :aria-label="label" @change="$emit('select',key)">
          <el-option v-for="option in unit" :key="option" :value="option">
            {{option}}<small v-if="isTwoStagePump(option)" class="he-pump-type" aria-hidden="true">双级</small>
          </el-option>
        </el-select>
        <input v-else-if="unit==='text'" v-model="values[key]" :aria-label="label" maxlength="60">
        <template v-else>
          <input :aria-label="label" inputmode="decimal" maxlength="24" :placeholder="key==='power'||key==='cost'?'选填':''"
            :value="editing===key?raw:converted(study,values[key],unit)" @input="input($event,key,unit)" @blur="editing=undefined">
          <small>{{units(study,unit).label}}</small>
        </template>
      </label>
    </template>
  </div>
</template>
<style scoped>
.gs-fields{grid-template-columns:repeat(auto-fit,minmax(min(210px,100%),1fr));gap:6px 10px}
label :is(input,.el-select){flex:1;min-width:0;width:100%}
.gs-fields input[inputmode]{border-radius:999px!important}
.he-pump-type{margin-inline-start:10px;color:var(--pdm-text-soft);font-size:var(--pdm-font-size-caption)}
</style>
