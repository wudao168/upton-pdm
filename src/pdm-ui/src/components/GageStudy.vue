<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import { ElAutocomplete } from 'element-plus'
import { requestJson } from '../api'
import { createClientUuid } from '../clientId'
import { matchingReferences, type ReferenceSuggestion } from '../designTools/referenceSuggestions'
import { showCalculatorPrintReport } from '../designTools/calculatorPrint'
import { analyzeMachine, freshMachine, machineSpecifications, readSavedMachine, type MachineOptions } from '../designTools/machineCapability'
import type { ProjectSummary } from '../types'
import { analyze, fields, fmt, fresh, keys, maxSamples, parameter, pasted, timing, readSavedGage, gageProjectSavedEvent, type SavedGage, type GageSummary as Summary, type Study } from '../gageStudy'
import CalculatorPrintFrame from './CalculatorPrintFrame.vue'
import GageCharts from './GageCharts.vue'
import GageHistory from './GageHistory.vue'
import GageStudyDate from './GageStudyDate.vue'
import './gageStudy.css'

const props=defineProps<{scope?:string;token:string;author:string;companyName?:string;projects?:readonly ProjectSummary[];active:boolean;machine?:boolean;projectReport?:{study:Study;summary:Summary}}>()
const reportType = props.machine ? 'machine' : 'gage'
const api = '/api/design-tools/' + reportType
const reportPrefix = props.machine ? 'CM' : 'CG'
const studyName = props.machine ? '机器能力分析' : '量具分析'
const reportTitle = props.machine ? 'Cm / Cmk 机器能力分析报告' : 'Cg / Cgk 量具能力分析报告'
const createStudy = () => (props.machine ? freshMachine : fresh)(props.author, props.companyName)

const data=ref<Study & {machine?:MachineOptions}>(props.projectReport?.study??createStudy()),saved=ref<Summary|undefined>(props.projectReport?.summary),tab=ref(props.projectReport?'report':'input'),message=ref(''),busy=ref(false),ready=ref(false)
const printing=ref(false),dirty=ref(false)
const printRoot=ref<HTMLElement>()
const analysis=computed(()=>props.machine?analyzeMachine(data.value):analyze(data.value)),a=computed(()=>analysis.value.result),time=computed(()=>timing(data.value))
const indices = computed(() => {
  const result = a.value
  const machine = data.value.machine
  if (props.machine && machine) {
    const capability = result && 'cmk' in result ? result : undefined
    return [
      { name: 'Cm', value: capability?.cm, pass: capability?.passCm, minimum: machine.cmMin, unavailable: machine.specification !== 'both' },
      { name: 'Cmk', value: capability?.cmk, pass: capability?.passCmk, minimum: machine.cmkMin, unavailable: false },
    ]
  }
  const gage = result && 'cgk' in result ? result : undefined
  return [
    { name: 'Cg', value: gage?.cg, pass: gage?.passG, minimum: data.value.cgMin, unavailable: false },
    { name: 'Cgk', value: gage?.cgk, pass: gage?.passK, minimum: data.value.cgkMin, unavailable: false },
  ]
})
const filled=computed(()=>data.value.values.filter(v=>v.trim()).length)
const params=computed(()=>data.value.params.filter(p=>Object.values(p).some(s=>s.trim())))
const rows=computed(()=>Math.ceil(data.value.values.length/5))
watch(()=>[props.companyName,props.author] as const,([company,author])=>{
  if(!saved.value){data.value.company=company||'';data.value.tester=author.trim()||'姓名待补充'}
})
const selected=computed(()=>data.value.projectId)
const detailKeys=keys.filter(key=>key!=='project')
const reportNo=computed(()=>saved.value?reportPrefix+'-'+saved.value.id.toUpperCase():'未保存')
const controls=[['percent','公差占比 (%)'],['sigma','研究变差 (σ)'],['cgMin','Cg 下限'],['cgkMin','Cgk 下限']] as const
const templateKey=()=>props.scope?'pdm.'+reportType+'.params.v1.'+props.scope:''
const templateLabel=ref(''),templateOpen=ref(false)
type ParameterSet=ReturnType<typeof parameter>[]
const presets=ref<Record<string,ParameterSet>>({})
function refreshPresets(){
 try{const value=JSON.parse(localStorage.getItem(templateKey())||'{}');presets.value=Object.fromEntries(Object.entries(value).filter(([name,rows])=>name.trim()&&Array.isArray(rows)&&rows.every(p=>p&&['name','value','unit','note'].every(k=>typeof p[k]==='string')))) as Record<string,ParameterSet>}catch{presets.value={}}
}
function savePreset(){
 const name=templateLabel.value.trim()
 if(!name||!params.value.length){message.value='请填写模板名称和至少一个参数。';return}
 if(Object.hasOwn(presets.value,name)&&!window.confirm('覆盖此账号的同名参数模板？'))return
 try{const next={...presets.value,[name]:params.value.map(p=>({...p}))};localStorage.setItem(templateKey(),JSON.stringify(next));presets.value=next;message.value='已保存本机个人参数模板。'}catch{message.value='本机空间不足，无法保存参数模板。'}
}
function loadPreset(name:string){
 if(!Object.hasOwn(presets.value,name))return
 if(params.value.length&&!window.confirm('使用模板将替换当前测试参数，确定继续？'))return
 data.value.params=presets.value[name].map(p=>({...p}));inputChanged()
}
watch(()=>props.scope,refreshPresets,{immediate:true})
const paramKeys=['name','value','unit','note'] as const
const error=computed(()=>!data.value.date?'请选择测试日期。':analysis.value.error||
  (params.value.some(p=>!p.name.trim()||!p.value.trim())?'请补全测试参数名称和参数值。':''))
const info=computed(()=>[
  ...keys.map(k=>[fields[k],data.value[k]]),
  ['测试日期',data.value.date],
  ...(data.value.item?[['测量项目',data.value.item]]:[]),
  ...(data.value.unit?[['测量单位',data.value.unit]]:[]),
  ...(data.value.start||data.value.end||data.value.seconds?[
    ['起止时间',[data.value.start,data.value.end].filter(Boolean).join(' ～ ')],
    ['单次节拍',data.value.seconds?data.value.seconds+' 秒':''],['预计工时',time.value.expected],
    ['实际用时',time.value.actual],['工时差',time.value.delta],['平均节拍',time.value.average]
  ]:[]),
  ...(props.machine && data.value.machine ? [
    ...(data.value.machine.specification !== 'upper' ? [['规格下限', data.value.lower]] : []),
    ...(data.value.machine.specification !== 'lower' ? [['规格上限', data.value.upper]] : []),
  ] : data.value.limits ? [['规格下限',data.value.lower],['规格上限',data.value.upper]] : [])
])
async function perform(fn:()=>Promise<void>){
  if(busy.value)return
  busy.value=true;message.value=''
  try{await fn()}catch{message.value='操作未完成，请核对网络、登录状态及当前公司权限后重试。'}
  finally{busy.value=false}
}
watch(()=>props.token,async token=>{
  if(props.projectReport){ready.value=true;return}
  ready.value=false
  try{await requestJson(api,{cache:'no-store'},token); if(token===props.token)ready.value=true}
  catch{message.value='无法加载'+studyName+'，请检查网络及使用权限。'}
},{immediate:true})
function changed(preserveLegacyFields=false){
  if(saved.value){
    if(!props.machine&&!preserveLegacyFields){
      for(const field of ['item','unit','start','end','seconds'] as const)delete data.value[field]
    }
    data.value.id=createClientUuid()
    saved.value=undefined
    data.value.company=props.companyName||''
    data.value.tester=props.author.trim()||'姓名待补充'
  }
  dirty.value=true;message.value=''
}
function inputChanged(preserveLegacyFields=false){changed(preserveLegacyFields);data.value.decision='';data.value.note=''}
function suggestProjects(query: string, accept: (items: ReferenceSuggestion[]) => void) {
  const keyword = selected.value && query === data.value.project ? '' : query
  accept(matchingReferences(props.projects, keyword, 'code'))
}

function updateProjectNumber(value: string | number) {
  const study = data.value
  const number = String(value)
  if (number === study.project) return
  if (study.projectId) {
    study.projectId = ''
    study.projectName = ''
    study.customer = ''
  }
  study.project = number
  // Autocomplete updates the text before emitting a selected project.
  queueMicrotask(() => {
    if (data.value === study && study.project === number && !study.projectId) inputChanged()
  })
}

function selectProject({ id }: ReferenceSuggestion) {
  if (id === selected.value) return
  const project = props.projects?.find(item => item.id === id)
  if (!project) return
  Object.assign(data.value, { projectId: project.id, project: project.code, projectName: project.name, customer: project.customerName || '' })
  inputChanged()
}
function resize(n:number){
  const v=data.value.values
  if(!Number.isInteger(n)||n<10||n>maxSamples){message.value='测量次数须为 10～1000 的整数。';return false}
  if(n<v.length&&v.slice(n).some(s=>s.trim())&&!window.confirm('减少次数将移除末尾已有读数，确定继续？'))return false
  data.value.values=Array.from({length:n},(_,i)=>v[i]??'')
  inputChanged();return true
}
function countChange(e:Event){
  const input=e.target as HTMLInputElement
  resize(Number(input.value));input.value=String(data.value.values.length)
}
function paste(text:string,start=0){
  const list=pasted(text)
  if(list?.length===0){message.value='没有可填入的读数。';return false}
  if(!list||start+list.length>maxSamples){message.value='请粘贴完整的数字列或矩形数据，最多 1000 个读数。';return}
  if(start+list.length>data.value.values.length&&!resize(start+list.length))return
  data.value.values.splice(start,list.length,...list);inputChanged()
  message.value='已按列粘贴 '+list.length+' 个读数。'
  return true
}
const pasteBox=ref(false),buffer=ref('')
function pasteToBuffer(event:ClipboardEvent){
  const text=event.clipboardData?.getData('text')||''
  const list=pasted(text)
  if(list?.length===0)return
  const input=event.target as HTMLTextAreaElement
  const before=input.value.slice(0,input.selectionStart)
  const after=input.value.slice(input.selectionEnd)
  const separator='    '
  const content=list?list.join(separator):text
  const insertion=(before && !/\s$/.test(before)?separator:'')+content+(after && !/^\s/.test(after)?separator:'')
  input.setRangeText(insertion,input.selectionStart,input.selectionEnd,'end')
  buffer.value=input.value
}
function fillBuffer(){
  if(paste(buffer.value)){pasteBox.value=false;buffer.value=''}
}
function enter(e:Event,next:number){
  const el=(e.target as HTMLElement).closest('table')?.querySelector<HTMLInputElement>('[data-reading="'+next+'"]')
  el?.focus();el?.select()
}
function reset(confirmMessage = '当前修改尚未保存，确定新建分析？'){
  if(dirty.value&&!window.confirm(confirmMessage))return
  data.value=createStudy();saved.value=undefined;dirty.value=false;message.value='';tab.value='input'
  pasteBox.value=false;buffer.value=''
}
function save(){
  if(error.value||saved.value)return
  const snapshot=JSON.stringify(data.value)
  void perform(async()=>{
    const summary=await requestJson<Summary>(api+'/records?id='+data.value.id,{method:'POST',headers:{'Content-Type':'application/json'},body:snapshot},props.token)
    if(!props.machine&&summary.projectId)window.dispatchEvent(new CustomEvent(gageProjectSavedEvent,{detail:summary.projectId}))
    if(JSON.stringify(data.value)===snapshot){saved.value=summary;dirty.value=false}
  })
}
function openRecord(id:string){
  if(dirty.value&&!window.confirm('当前修改尚未保存，确定打开历史记录？'))return
  void perform(async()=>{
    const record=await requestJson<SavedGage>(api+'/records/'+id,{cache:'no-store'},props.token)
    if(record.summary.id!==id)throw Error()
    const parsed=props.machine?readSavedMachine(record):readSavedGage(record)
    data.value=parsed;saved.value=record.summary;dirty.value=false;tab.value='report'
  })
}
function print(){
  if(!props.active||error.value||busy.value)return
  void perform(async()=>{
    const token=props.token
    const {project,product,item,device,date}=data.value
    printing.value=true
    try{
      await nextTick()
      if(!props.active||token!==props.token||!printRoot.value)return
      const task=showCalculatorPrintReport(printRoot.value,reportType,token,{
        project,product,detail:item?.trim()||device,date,
      })
      printing.value=false
      await task
    }catch{
      message.value='无法打开'+studyName+'报告的打印预览，请重试。'
    }finally{printing.value=false}
  })
}
</script>
<template>
<div v-if="!ready" class="design-tools__status">{{message||'正在加载'+studyName+'…'}}</div>
<div v-else class="gs-root">
  <el-tabs v-if="!projectReport" v-model="tab" class="gs-tabs" :aria-label="studyName+'页签'" :inert="busy">
    <el-tab-pane label="记录查询" name="history"/>
    <el-tab-pane label="数据录入" name="input"/>
    <el-tab-pane label="分析报告" name="report"/>
  </el-tabs>
  <header v-if="!projectReport && tab!=='history'" class="gs-toolbar">
    <div class="gs-actions" role="group" :aria-label="studyName+'操作'">
      <GageStudyDate v-model="data.date" :disabled="busy" @change="inputChanged(true)"/>
      <button type="button" class="btn-print pdm-secondary-action" :disabled="!!error||busy" @click="print">导出</button>
      <button type="button" class="pdm-danger-action" :disabled="busy" @click="reset('当前修改尚未保存，确定清空分析？')">清空</button>
      <button type="button" data-pdm-primary :disabled="busy||!!error||!!saved" @click="save">{{saved?'已保存':'保存'}}</button>
    </div>
  </header>
  <div v-if="message" role="status" class="gs-msg">{{message}}</div>
  <GageHistory v-if="tab==='history' && !projectReport" :route="api" :record-prefix="reportPrefix" :study-name="studyName" :token="token" :active="active" :inert="busy" @create="reset" @open="openRecord"/>
  <div v-else class="gs-body" :inert="busy&&!printing">
  <div v-if="tab==='input'" class="gs-stack gs-entry" @input="inputChanged()">
    <section class="gs-panel">
      <h3>产品及设备信息</h3>
      <div class="gs-fields">
        <label @input.stop>
          {{ fields.project }}
          <ElAutocomplete
            class="gs-project-number"
            popper-class="gs-project-suggestions"
            :model-value="data.project"
            :fetch-suggestions="suggestProjects"
            :debounce="0"
            aria-label="项目编号"
            placeholder="选择或输入"
            maxlength="100"
            clearable
            @update:model-value="updateProjectNumber"
            @select="item => selectProject(item as ReferenceSuggestion)"
          >
            <template #default="{ item }">{{ item.code }} · {{ item.name }}</template>
          </ElAutocomplete>
        </label>
        <label v-for="key in detailKeys" :key="key">{{ fields[key] }}<input v-model="data[key]" :readonly="key==='company'||key==='tester'||!!selected&&['projectName','customer'].includes(key)" maxlength="100"/></label>
        <template v-if="machine">
          <label>测量项目<input v-model="data.item" maxlength="100"/></label>
          <label>测量单位<input v-model="data.unit" maxlength="40"/></label>
        </template>
      </div>
    </section>
    <div class="gs-layout">
      <div class="gs-stack">
        <section class="gs-panel">
          <div class="gs-line"><h3>自定义测试参数</h3><button v-if="scope" class="pdm-secondary-action" @click="templateOpen=!templateOpen">个人模板</button><button data-pdm-primary @click="data.params.push(parameter());inputChanged()">添加参数</button></div>
          <div v-if="templateOpen" class="gs-line"><el-select placeholder="使用本机模板" :model-value="''" @change="loadPreset"><el-option v-for="(_,name) in presets" :key="name" :value="name"/></el-select><input v-model="templateLabel" maxlength="50" placeholder="模板名称"/><button data-pdm-primary @click="savePreset">保存模板</button></div>
          <table><thead><tr><th>参数名称</th><th>参数值</th><th>单位</th><th>备注</th><th style="width:74px">操作</th></tr></thead>
          <tbody><tr v-for="(p,i) in data.params" :key="i"><td v-for="key in paramKeys" :key="key"><input v-model="p[key]" maxlength="120" :aria-label="'参数第'+(i+1)+'行'+key"/></td>
          <td><button :disabled="!i" title="上移" @click="data.params.splice(i-1,0,...data.params.splice(i,1));inputChanged()">↑</button><button class="pdm-danger-action" @click="data.params.splice(i,1);inputChanged()">删除</button></td></tr>
          <tr v-if="!data.params.length"><td colspan="5">暂无自定义参数</td></tr></tbody></table>
        </section>
        <section class="gs-panel">
          <div class="gs-line"><h3>计算参数</h3><label v-if="!machine"><input type="checkbox" v-model="data.limits"/> 规格上下限</label><label><input type="checkbox" v-model="data.strict"/> 严格大于</label></div>
          <div v-if="machine && data.machine" class="gs-fields">
            <label>规格方式<el-select v-model="data.machine.specification" aria-label="规格方式" @change="inputChanged()">
              <el-option v-for="(label,key) in machineSpecifications" :key="key" :value="key" :label="label"/>
            </el-select></label>
            <label v-if="data.machine.specification !== 'upper'">规格下限<input v-model="data.lower" inputmode="decimal"/></label>
            <label v-if="data.machine.specification !== 'lower'">规格上限<input v-model="data.upper" inputmode="decimal"/></label>
            <label>研究变差 (σ)<input v-model="data.sigma" inputmode="decimal"/></label>
            <label v-if="data.machine.specification === 'both'">Cm 下限<input v-model="data.machine.cmMin" inputmode="decimal"/></label>
            <label>Cmk 下限<input v-model="data.machine.cmkMin" inputmode="decimal"/></label>
          </div>
          <div v-else class="gs-fields">
            <label>参考值<input v-model="data.reference"/></label>
            <template v-if="data.limits"><label>规格下限<input v-model="data.lower"/></label><label>规格上限<input v-model="data.upper"/></label></template>
            <label v-else>总公差<input v-model="data.tolerance"/></label>
            <label v-for="[key,label] in controls" :key="key">{{label}}<input v-model="data[key]"/></label>
          </div>
        </section>
      </div>
      <div class="gs-stack">
        <div class="gs-metrics">
          <article v-for="metric in indices" :key="metric.name" class="pdm-stat-card" :class="{'is-danger':metric.pass===false}">
            <span>{{metric.name}}</span><strong :data-gage-pass="metric.pass">{{metric.unavailable?'不适用':metric.value?.toFixed(3)??'待计算'}}</strong>
            <small v-if="!metric.unavailable">{{data.strict?'＞':'≥'}} {{metric.minimum}}</small>
          </article>
          <article class="pdm-stat-card" :class="{'is-danger':a && !a.pass}">
            <span>综合判定</span><strong :data-gage-pass="a?.pass">{{a?(a.pass?'合格':'不合格'):'待计算'}}</strong>
            <small>{{filled}} / {{data.values.length}} {{machine?'件':'次'}}</small>
          </article>
        </div>
        <section class="gs-panel gs-measurements"><div class="gs-line"><h3>测量数据 {{filled}} / {{data.values.length}}</h3>
          <label>{{machine?'样本数':'次数'}} <input type="number" min="10" :max="maxSamples" step="1" :value="data.values.length" @change="countChange"/></label>
          <button class="pdm-secondary-action" @click="pasteBox=!pasteBox">粘贴数据</button>
          <button class="pdm-danger-action" @click="data.values.fill('');inputChanged()">清空</button></div>
          <p v-if="machine">按生产顺序录入，同一台设备连续生产的每件样本填一个测量值。</p>
          <div v-if="pasteBox" class="gs-line"><textarea v-model="buffer" @input.stop @paste.prevent="pasteToBuffer" placeholder="从 Excel 粘贴，按列依次读取"/><button data-pdm-primary @click="fillBuffer">填入</button></div>
          <div class="gs-scroll"><table class="gs-readings"><thead><tr><template v-for="i in 5" :key="i"><th>序号</th><th>测量值</th></template></tr></thead>
          <tbody><tr v-for="r in rows" :key="r"><template v-for="idx in [0,1,2,3,4].map(c=>c*rows+r-1)" :key="idx">
            <td>{{idx<data.values.length?idx+1:''}}</td><td><input v-if="idx<data.values.length" v-model="data.values[idx]" :data-reading="idx" :aria-label="'第'+(idx+1)+'次测量'" @keydown.enter.prevent="enter($event,idx+1)" @paste.prevent="paste($event.clipboardData?.getData('text')||'',idx)"/></td>
          </template></tr></tbody></table></div>
          <div v-if="a" class="gs-line">均值 {{fmt(a.mean)}}　标准差 {{fmt(a.sd)}}<template v-if="'bias' in a">　偏倚 {{fmt(a.bias)}}</template></div>
          <p v-if="error" role="alert">{{error}}</p><p v-else>{{a?.conclusion}}</p>
        </section>
      </div>
    </div>
  </div>
  <div v-if="tab==='report'&&!a" class="gs-panel">{{error}}</div>
  <Teleport v-if="(tab==='report'||printing)&&a" to="body" :disabled="!printing">
    <div ref="printRoot" :class="{'cycle-time-print print-root':printing}" class="gs-report">
    <CalculatorPrintFrame :printing="printing" :company="data.company||companyName" :title="reportTitle" :meta="[data.project,data.product,data.item||data.device]" :document-number="reportNo"><article class="ct-paper">
      <section class="gs-panel"><h3>项目信息</h3>
        <div class="gs-info"><div v-for="[label,value] in info" :key="label">{{label}}　<b>{{value||'—'}}</b></div></div>
        <div v-if="params.length" class="gs-info"><div v-for="(p,i) in params" :key="i">{{p.name}}　{{p.value}} {{p.unit}} {{p.note}}</div></div>
      </section>
      <div class="gs-layout gs-results">
        <GageCharts :a="a" :reference="'x' in a?a.x:undefined" :lower="'x' in a?a.x-a.width/2:a.lower"
          :upper="'x' in a?a.x+a.width/2:a.upper" :unit="data.unit||'读数'"/>
        <div class="gs-stack">
          <div class="gs-index-pair">
            <section v-for="metric in indices" :key="metric.name" class="pdm-stat-card gs-index" :class="{'is-danger':metric.pass===false}">
              <span>{{metric.name}}</span><strong :data-gage-pass="metric.pass">{{metric.unavailable?'不适用':metric.value?.toFixed(3)}}</strong>
              <div v-if="!metric.unavailable"><strong :data-gage-pass="metric.pass">{{metric.pass?'合格':'不合格'}}</strong>　{{a.sign}} {{metric.minimum}}</div>
            </section>
          </div>
          <section class="gs-panel"><h3>统计结果</h3><table><tbody><tr v-for="r in a.stats.length/2" :key="r"><template v-for="i in [r*2-2,r*2-1]" :key="i"><th>{{a.stats[i][0]}}</th><td>{{a.stats[i][1]}}</td></template></tr></tbody></table></section>
          <section class="gs-panel gs-conclusion"><div><b>分析结论　</b>{{a.conclusion}}</div>
            <div v-if="!printing&&!projectReport" class="gs-line"><b>结果确认</b><label v-for="v in ['同意','不同意','']" :key="v"><input v-model="data.decision" type="radio" :value="v" @change="changed()"/>{{v||'待确认'}}</label><input v-model="data.note" placeholder="确认意见" maxlength="500" @input="changed()"/></div>
            <div>确认结果　{{data.decision||'待确认'}}　{{data.note}}　确认人　{{data.decision&&saved?saved.author:'________'}}　{{data.decision&&saved?saved.saved.slice(0,10):''}}</div>
            <p v-if="error">{{error}}</p>
          </section>
          <section class="gs-panel"><h3>计算过程</h3><p>{{machine?'m 为研究变差倍数，s 为样本标准差。':'偏倚 = 均值 − 参考值　Sg 为样本标准差'}}</p><p v-for="f in a.formulas" :key="f">{{f}}</p></section>
        </div>
      </div>
      <section v-if="printing||projectReport" class="gs-original"><h3>原始测量数据 · <span class="ct-paper-document-number">{{ reportNo }}</span></h3><table><thead><tr><template v-for="i in 5" :key="i"><th>序号</th><th>测量值</th></template></tr></thead><tbody>
        <tr v-for="r in rows" :key="r"><template v-for="idx in [0,1,2,3,4].map(c=>c*rows+r-1)" :key="idx"><td>{{idx<a.n?idx+1:''}}</td><td>{{data.values[idx]}}</td></template></tr>
      </tbody></table></section>
    </article></CalculatorPrintFrame>
    </div>
  </Teleport>
  </div>
</div>
</template>
