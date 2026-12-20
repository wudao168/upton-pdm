<script setup lang="ts">
import { ElAutocomplete } from 'element-plus'
import { matchingReferences, type ReferenceSuggestion } from '../designTools/referenceSuggestions'
import type { ProjectSummary } from '../types'
import type { StudyHeader } from '../designTools/useStudyRecord'

const props=defineProps<{study:StudyHeader;projects?:readonly ProjectSummary[]}>()
const labels = [['projectName','项目名称'],['customer','客户名称'],['product','产品名称'],['item','方案名称']] as const
function suggest(query:string,accept:(options:ReferenceSuggestion[])=>void) {
  accept(matchingReferences(props.projects,props.study.projectId && query===props.study.project?'':query,'code'))
}
function projectInput(value:string|number) {
  const s = props.study
  if (s.projectId && String(value)!==s.project) Object.assign(s,{projectId:'',projectName:'',customer:''})
  s.project = String(value)
}
function choose(option:ReferenceSuggestion) {
  const p = props.projects?.find(item=>item.id===option.id)
  if(p) Object.assign(props.study,{projectId:p.id,project:p.code,projectName:p.name,customer:p.customerName||''})
}
</script>

<template>
  <section class="gs-panel">
    <h3>项目及方案信息</h3>
    <div class="gs-fields">
      <label>项目编号
        <ElAutocomplete class="gs-project-number" popper-class="gs-project-suggestions" aria-label="项目编号"
          :model-value="study.project" :fetch-suggestions="suggest" :debounce="0" placeholder="选择或输入" :maxlength="120" clearable
          @update:model-value="projectInput" @select="option => choose(option as ReferenceSuggestion)">
          <template #default="{item}">{{item.code}} · {{item.name}}</template>
        </ElAutocomplete>
      </label>
      <label v-for="[key,label] in labels" :key="key">{{label}}
        <input v-model="study[key]" :aria-label="label" :maxlength="key==='item'?80:120" :readonly="!!study.projectId && (key==='projectName'||key==='customer')">
      </label>
    </div>
  </section>
</template>
