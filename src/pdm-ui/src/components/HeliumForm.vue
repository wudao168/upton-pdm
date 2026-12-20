<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { applyHeliumPreset, applyPumpPreset, maxPumpGroups, newPumpGroup, pipeSizes, type PumpGroup } from '../designTools/helium'
import { installedPower, pumpName, type Key, type Plan } from '../designTools/heliumDisplay'
import { pipeFields, pipeRows, pumpFields, sections } from '../designTools/heliumFields'
import HeliumControls from './HeliumControls.vue'

const props=defineProps<{study:Plan}>()
const s=computed(()=>props.study)
const groups=computed(()=>sections(s.value))
const pipes=computed(()=>pipeRows(s.value))
const index=ref(0)
const selector=ref<HTMLElement>()
const pump=computed(()=>s.value.pumpGroups[index.value])
const atLimit=computed(()=>s.value.pumpGroups.length>=maxPumpGroups)
const shared=computed(()=>s.value.mainConnection==='共用主抽阀')
const presetKeys = ['detector','mode','holding','backing','partPump','recoverPump'] as const
watch(s,()=>{index.value=0},{flush:'sync'})
watch(index,()=>{
  const list=selector.value
  const selected=list?.querySelector<HTMLElement>('button[aria-pressed=true]')
  if(!list||!selected)return
  const top=selected.offsetTop,bottom=top+selected.offsetHeight
  if(top<list.scrollTop)list.scrollTop=top
  else if(bottom>list.scrollTop+list.clientHeight)list.scrollTop=bottom-list.clientHeight
},{flush:'post'})
function select(key:Key) {
  const field=presetKeys.find(name=>name===key)
  if(field) applyHeliumPreset(s.value,field)
}
function selectPump(key:keyof PumpGroup) {
  if(key==='sv'||key==='wau') applyPumpPreset(pump.value,key)
}
function append(copy:boolean) {
  if(atLimit.value)return
  const next=copy?{...pump.value}:newPumpGroup()
  index.value=s.value.pumpGroups.push(next)-1
}
function remove() {
  const list=s.value.pumpGroups
  if(list.length<=1 || !window.confirm('确定删除第 '+(index.value+1)+' 组主抽泵和对应支管？'))return
  list.splice(index.value,1)
  index.value=Math.min(index.value,list.length-1)
}
</script>
<template>
  <div class="gs-stack he-form">
    <section v-for="group in groups" :key="group.title" class="gs-panel">
      <div v-if="group.title==='主抽泵组'" class="gs-line">
        <h3>主抽泵组 · {{s.pumpGroups.length}} 组</h3>
        <button data-pdm-primary :disabled="atLimit" @click="append(false)">新增泵组</button>
        <button class="pdm-secondary-action" :disabled="atLimit" @click="append(true)">复制泵组</button>
        <button class="pdm-danger-action" :disabled="s.pumpGroups.length===1" @click="remove">删除泵组</button>
      </div>
      <h3 v-else>{{group.title}}</h3>
      <HeliumControls v-if="group.rows.length" :study="s" :values="s" :rows="group.rows" @select="select"/>
      <template v-if="group.title==='主抽泵组'">
        <small>{{shared?'各支管汇流，经同一主抽阀接入箱体。公共主管只计算一次。':'每组通过独立支管和主抽阀接入箱体。'}}管道尺寸在下方「真空管道与阀件」设置。</small>
        <nav v-if="s.pumpGroups.length>1" :ref="element=>selector=element as HTMLElement" class="he-selector" aria-label="选择要编辑的主抽泵组">
          <button v-for="(g,i) in s.pumpGroups" :key="i" class="pdm-text-action" :aria-pressed="i===index" @click="index=i">
            <b>第 {{i+1}} 组</b><span>{{pumpName(g)}}</span><span>{{g.mainPipe}} · {{g.mainLength||'—'}} m</span>
          </button>
        </nav>
        <HeliumControls :key="index" :study="s" :values="pump" :rows="pumpFields(pump)" @select="selectPump"/>
        <details :key="'curve'+index" :open="!!pump.curve">
          <summary>第 {{index+1}} 组实测抽速曲线 · {{pump.curve?'优先使用录入曲线':'使用预设模型'}}</summary>
          <small>从 Excel 粘贴两列数字，每行一个工况点。更换机型时请同步核对或清空本组曲线。</small>
          <textarea v-model="pump.curve" aria-label="单组抽速曲线" placeholder="绝压 mbar，单组抽速 m³/h" maxlength="64000"/>
        </details>
        <small v-if="installedPower(s)">莱宝 RUTA · 400 V / 50 Hz · 主抽机组参考装机功率合计 {{installedPower(s)}} kW</small>
      </template>
      <template v-if="group.title==='真空管道与阀件'">
        <div class="he-pipes">
          <table aria-label="真空管道" data-pdm-column-layout="custom" data-pdm-min-width="415">
            <colgroup><col style="width:15%"><col style="width:23%"><col span="4"></colgroup>
            <thead><tr><th>支路</th><th>规格</th><th v-for="[k,title] in pipeFields" :key="k">{{title}}</th></tr></thead>
            <tbody><tr v-for="row in pipes" :key="row.name">
              <th>{{row.name}}</th>
              <td><el-select v-model="row.size" :aria-label="row.name+'管道规格'" size="small">
                <el-option v-for="option in pipeSizes" :key="option" :value="option"/>
              </el-select></td>
              <td v-for="field in row.fields" :key="field.title"><input v-model="field.value" inputmode="decimal" :aria-label="row.name+field.title" maxlength="18"></td>
            </tr></tbody>
          </table>
        </div>
        <small v-if="shared">公共主管从真空箱到汇流点，各组支管从汇流点到泵组。支管长度、弯头和附加长度均为 0 时按直接汇流计算。</small>
      </template>
      <small v-if="group.hint">{{group.hint}}</small>
      <textarea v-if="group.title==='单位及选型信息'" v-model="s.notes" placeholder="选型备注、曲线来源或标定条件" aria-label="选型备注" maxlength="400"/>
    </section>
  </div>
</template>
<style scoped>
.he-form{gap:7px}
.he-form td input{border-radius:999px!important}
.he-form summary{cursor:pointer;color:var(--pdm-theme-accent)}
.he-form textarea{width:100%;margin-top:4px;min-height:55px}
.he-selector{position:relative;display:grid;grid-template-columns:minmax(0,1fr);gap:3px;max-height:155px;overflow:auto}
.he-selector button.pdm-text-action{display:grid;grid-template-columns:auto minmax(0,1fr) auto;gap:12px;text-align:left;align-items:center;width:100%;height:auto;min-height:28px;padding:3px 10px;color:var(--pdm-text);border-radius:8px;font-size:var(--pdm-font-size-body)}
.he-selector button:focus-visible{outline:2px solid var(--pdm-theme-accent);outline-offset:-2px}
.he-selector button span{white-space:normal;overflow-wrap:anywhere}
.he-selector button[aria-pressed=true],.he-selector button:hover{background:color-mix(in srgb,var(--pdm-theme-accent) 10%,var(--pdm-surface))}
.he-selector button[aria-pressed=true] b{color:var(--pdm-theme-accent)}
.he-pipes{overflow:auto;max-height:340px}
.he-form .he-pipes table{min-width:415px}
.he-form .he-pipes :is(td,th){padding:2px}
.he-pipes thead th{position:sticky;top:0;z-index:1;background:color-mix(in srgb,var(--pdm-theme-accent) 7%,var(--pdm-surface))}
</style>
