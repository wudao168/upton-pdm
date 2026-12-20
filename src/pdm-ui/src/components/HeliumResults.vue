<script setup lang="ts">
import { computed } from 'vue'
import { converted, format, model, resultEntries, units, type Snapshot } from '../designTools/heliumDisplay'
import { pipeFields, pipeRows, sections } from '../designTools/heliumFields'
import CalculatorPrintFrame from './CalculatorPrintFrame.vue'
import HeliumPlot from './HeliumPlot.vue'

const props=defineProps<Snapshot & {printing:boolean; documentNumber:string}>()
const info=computed(()=>{
  const s=props.study
  return [['项目编号',s.project],['项目名称',s.projectName],['客户名称',s.customer],['产品名称',s.product],
    ['方案名称',s.item],['日期',s.date],['编制人',s.tester],['模型','单箱 · V'+s.revision]]
})
const entries=computed(()=>resultEntries(props))
const pipes=computed(()=>pipeRows(props.study))
const curves=computed(()=>props.study.pumpGroups.flatMap((g,i)=>g.curve.trim()?[{n:i+1,text:g.curve.trim().split(/[\r\n;；]+/).join(' ｜ ')}]:[]))
const inputs=computed(()=>{
  const s=props.study
  return sections(s).flatMap(section=>section.rows.flatMap(([key,label,unit,visible=true])=>{
    if(!visible||!s[key]||['power','cost','leakUnit','pressureUnit','fillUnit'].includes(key))return []
    if(typeof unit!=='string'||unit==='text')return [[label,s[key]]]
    return [[label,converted(s,s[key],unit)+' '+units(s,unit).label]]
  }))
})
</script>
<template>
  <CalculatorPrintFrame :printing="printing" :company="study.company" title="氦检分析报告"
    :meta="[study.project,study.product,study.item]" :document-number="documentNumber">
    <article class="ct-paper">
      <section class="gs-panel">
        <div class="gs-line"><h3>{{printing?'项目及方案信息':'氦检分析报告'}}</h3><small v-if="!printing">{{documentNumber}}</small></div>
        <div class="gs-info"><div v-for="[k,v] in info" :key="k">{{k}}　<b>{{v||'—'}}</b></div></div>
      </section>
      <section class="gs-panel">
        <h3>单箱选型结果 · {{result.verdict}}</h3>
        <div class="gs-info">
          <div>箱体容积　<b>{{+result.volume.toFixed(3)}} L</b></div>
          <div>有效容积　<b>{{+result.freeVolume.toFixed(3)}} L</b></div>
          <div v-for="[k,v,u] in entries" :key="k">{{k}}　<b>{{v}} {{v==='—'?'':u}}</b></div>
        </div>
        <p v-for="w in result.warnings" :key="w" class="is-danger">{{w}}</p>
      </section>
      <div class="gs-layout gs-results">
        <HeliumPlot v-for="kind in [0,3,2,5]" :key="kind" :study="study" :kind="kind" :result="result" :printing="true" :time="0"/>
      </div>
      <section class="gs-panel">
        <h3>输入条件 · 真空侧为绝压</h3>
        <div class="gs-info"><div v-for="[k,v] in inputs" :key="k">{{k}}　<b>{{v}}</b></div></div>
      </section>
      <section class="gs-panel he-table">
        <h3>主抽泵组 · {{study.pumpGroups.length}} 组 · {{study.mainConnection}}</h3>
        <table aria-label="主抽泵组明细">
          <thead><tr><th>泵组</th><th>旋片泵</th><th>抽速 m³/h</th><th>极限压力 {{study.pressureUnit}}</th>
            <th>罗茨泵</th><th>抽速 m³/h</th><th>允许压差 {{study.pressureUnit}}</th><th>终点箱口贡献 L/s</th></tr></thead>
          <tbody><tr v-for="(g,i) in study.pumpGroups" :key="i">
            <th>第 {{i+1}} 组</th><td>{{model(g,'sv')}}</td><td>{{g.svSpeed}}</td><td>{{converted(study,g.svUltimate,'pressure')}}</td>
            <td>{{model(g,'wau')}}</td><td>{{g.wau==='无'?'—':g.wauSpeed}}</td><td>{{g.wau==='无'?'—':converted(study,g.maxDelta,'pressure')}}</td>
            <td>{{format(result.branches[i].speed)}}</td>
          </tr></tbody>
        </table>
        <p v-for="curve in curves" :key="curve.n">第 {{curve.n}} 组实测抽速曲线（mbar，m³/h）　{{curve.text}}</p>
      </section>
      <section class="gs-panel he-table">
        <h3>管路与阀件</h3>
        <table aria-label="管路明细">
          <thead><tr><th>支路</th><th>规格</th><th v-for="[k,title] in pipeFields" :key="k">{{title}}</th></tr></thead>
          <tbody><tr v-for="row in pipes" :key="row.name">
            <th>{{row.name}}</th><td>{{row.size}}</td><td v-for="f in row.fields" :key="f.title">{{f.value}}</td>
          </tr></tbody>
        </table>
        <p v-if="study.mainConnection==='共用主抽阀'">公共主管只计算一次，支管长度、弯头和附加长度均为零时按直接汇流估算。</p>
      </section>
      <div class="gs-layout gs-results">
        <HeliumPlot v-for="kind in [1,4]" :key="kind" :study="study" :kind="kind" :result="result" :printing="true" :time="0"/>
      </div>
      <section class="gs-panel gs-conclusion">
        <h3>计算依据与校验</h3>
        <p v-for="source in result.sources" :key="source">{{source}}</p>
        <p>按等温、均匀混合与恒定气载估算。检漏支路有效抽速和箱侧并抽共同影响响应与信号。请使用实测抽空曲线、标准漏孔和本底记录复核后选型。</p>
        <p v-if="study.notes">备注　{{study.notes}}</p>
      </section>
    </article>
  </CalculatorPrintFrame>
</template>
<style scoped>
.he-table{overflow-wrap:anywhere}
.he-table tr{break-inside:avoid}
.he-table h3{break-after:avoid}
.gs-root .he-table{overflow:auto}
.gs-root .he-table table{min-width:600px}
</style>
