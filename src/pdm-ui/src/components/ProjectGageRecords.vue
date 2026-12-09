<script setup lang="ts">
import {onBeforeUnmount,ref,watch} from 'vue'
import {requestJson} from '../api'
import {gageProjectSavedEvent,readSavedGage,type GageSummary,type SavedGage,type Study} from '../gageStudy'
import GageStudy from './GageStudy.vue'

const props=defineProps<{projectId:string;token:string}>()
type Row=GageSummary & {ownerId:string}
const rows=ref<Row[]>([]),page=ref(0),more=ref(false),loading=ref(false),error=ref('')
const pending=ref(''),dialog=ref(false),selected=ref<{study:Study;summary:GageSummary}>()
let listRequest:AbortController|undefined,detailRequest:AbortController|undefined
const url=()=>'/api/projects/'+encodeURIComponent(props.projectId)+'/quality-acceptance/gage-records'
async function load(next:number){
  listRequest?.abort()
  const request=new AbortController()
  listRequest=request; loading.value=true; error.value=''
  try{
    const data=await requestJson<{items:Row[];more:boolean}>(url()+'?offset='+next*15,{cache:'no-store',signal:request.signal},props.token)
    if(!request.signal.aborted){rows.value=data.items;more.value=data.more;page.value=next}
  }catch{if(!request.signal.aborted){rows.value=[];more.value=false;error.value='无法读取项目量具报告，请核对权限或刷新重试。'}}
  finally{if(listRequest===request)loading.value=false}
}
async function open(row:Row){
  detailRequest?.abort()
  const request=new AbortController()
  detailRequest=request; pending.value=row.id; error.value=''
  try{
    const record=await requestJson<SavedGage>(url()+'/'+row.ownerId+'/'+row.id,{cache:'no-store',signal:request.signal},props.token)
    if(request.signal.aborted)return
    if(record.summary.id!==row.id||record.summary.projectId!==props.projectId)throw Error()
    selected.value={study:readSavedGage(record),summary:record.summary}; dialog.value=true
  }catch{if(!request.signal.aborted)error.value='无法打开该报告，请核对项目及查看权限。'}
  finally{if(detailRequest===request)pending.value=''}
}
function saved(event:Event){if((event as CustomEvent<string>).detail===props.projectId)void load(0)}
watch([()=>props.projectId,()=>props.token],()=>{
  detailRequest?.abort(); dialog.value=false;selected.value=undefined;rows.value=[];page.value=0;more.value=false
  void load(0)
},{immediate:true})
window.addEventListener(gageProjectSavedEvent,saved)
onBeforeUnmount(()=>{window.removeEventListener(gageProjectSavedEvent,saved);listRequest?.abort();detailRequest?.abort()})
</script>
<template>
  <section class="gs-project-records" aria-label="项目 Cg/Cgk 分析报告">
    <div class="gs-line"><h3>Cg/Cgk 分析报告</h3><button type="button" class="pdm-secondary-action" :disabled="loading" @click="load(page)">刷新</button></div>
    <p v-if="error" role="alert">{{error}}</p>
    <div v-if="rows.length" class="validation-plan__table-scroll">
      <table><thead><tr><th>报告名称</th><th>保存人</th><th>保存时间</th><th>操作</th></tr></thead><tbody>
        <tr v-for="row in rows" :key="row.ownerId+row.id"><td>{{row.title}}</td><td>{{row.author}}</td><td>{{new Date(row.saved.replace(/Z?$/,'Z')).toLocaleString('zh-CN')}}</td>
          <td><button type="button" class="pdm-text-action" :disabled="!!pending" @click="open(row)">查看报告</button></td></tr>
      </tbody></table>
    </div>
    <p v-else-if="!error">{{loading?'正在查询报告…':'暂无关联的 Cg/Cgk 分析报告'}}</p>
    <div v-if="page||more" class="gs-line"><button :disabled="loading||!page" @click="load(page-1)">上一页</button>第 {{page+1}} 页<button :disabled="loading||!more" @click="load(page+1)">下一页</button></div>
    <el-dialog v-model="dialog" title="Cg/Cgk 分析报告" width="min(1450px, 96vw)" append-to-body destroy-on-close>
      <GageStudy v-if="dialog&&selected" :project-report="selected" :token="token" author="" active/>
    </el-dialog>
  </section>
</template>
