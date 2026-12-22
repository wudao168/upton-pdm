<script setup lang="ts">
import { computed } from 'vue'
import { cycleExceedsTarget,fmt,isLimitFailure,titleOf,type Check,type MotionStudy,type MotionResult } from '../designTools/motion'
import { isDemand } from '../designTools/motionDemand'
import { motionReference,type EntryGuide } from '../designTools/motionEntry'
import { motionRequirements } from '../designTools/motionRequirements'
import { motionRisks } from '../designTools/motionRisk'
import { defaultReferenceRpm } from '../designTools/motionAdvice'
import type { Controls } from '../designTools/motionVerification'

const props=defineProps<{study:MotionStudy;result:MotionResult;guide?:EntryGuide;controls:Controls}>()
const shortCheckNames=new Map([
  ['周期有效扭矩','有效扭矩'],['电机峰值扭矩','峰值扭矩'],['最高转速','转速'],
])
function torquePair(firstLabel:string,first:string,secondLabel:string,second:string){
  const unit=' N·m'
  const sharedUnit=first.endsWith(unit)&&second.endsWith(unit)
  return firstLabel+' '+(sharedUnit?first.slice(0,-unit.length):first)+' · '+secondLabel+' '+second
}
function checkText(check:Check){
  const label=shortCheckNames.get(check.label)??check.label
  if(check.ratio!=null)return label+' '+fmt(check.ratio*100,2)+'%'
  return check.required!=null?label+' '+check.need+' / '+check.limit:label
}
const risks=computed(()=>motionRisks(props.study,props.result))
const rows=computed(()=>props.result.axes.map(axis=>{
  const {study,result}=props
  const x=result.byAxis[axis]
  const demand=isDemand(study)
  const groups=motionRequirements(study,result,axis,props.controls[axis].referenceRpm || defaultReferenceRpm)
  const [motor,,gear]=groups
  const failed=x.checks.filter(isLimitFailure)
  const passed=x.checks.filter(check=>check.state==='满足')
  return {axis,x,motor:motor.items,gear:gear.items,
    motorName:x.motor.model&&!demand?titleOf(x.motor):'',
    gearName:x.gear?.model&&!demand?titleOf(x.gear):'',
    results:[{label:'未通过',tone:'over',checks:failed},
      {label:'通过',tone:'',checks:passed}].filter(group=>group.checks.length)}
}))
const allChecks=computed(()=>{
  const {result,study}=props
  const checks=result.axes.flatMap(axis=>result.byAxis[axis].checks
    .filter(check=>check.state==='满足'||isLimitFailure(check)).map(check=>({...check,axis:axis+' 轴'})))
  if(study.target>0)checks.push({axis:'整机',label:'整机节拍',need:fmt(result.cycle,3)+' s',limit:fmt(study.target,3)+' s',
    state:cycleExceedsTarget(result.cycle,study.target)?'超限':'满足',ratio:result.cycle/study.target})
  return checks
})
const references=computed(()=>risks.value.filter(check=>!isLimitFailure(check)).map(check=>({
  axis:check.axis==='整机'?check.axis:check.axis+' 轴',label:check.label,
  ...motionReference(props.study,check.axis,check,props.guide),
})))
</script>

<template>
  <section class="gs-panel ms-fit" aria-label="电机与减速机选型结果">
    <div class="gs-scroll">
      <table class="ms-main-results" aria-label="各轴电机与减速机需求" data-pdm-column-layout="custom" data-pdm-min-width="660">
        <thead><tr><th scope="col">轴</th><th scope="col">电机（每台）</th>
          <th scope="col">减速机（每台）</th>
          <th scope="col" title="有百分比时显示需求值占对应限值的比例。">校核</th></tr></thead>
        <tbody>
          <tr v-for="row in rows" :key="row.axis">
            <th scope="row">{{row.axis}}</th>
            <td>
              <b>{{row.motorName || row.x.motors+' 台 · 电机需求'}}</b>
              <span>{{torquePair('峰值',row.motor[1].value,'有效',row.motor[0].value)}}</span>
              <span :title="row.motor[3].detail">最高 {{row.motor[2].value}} · 功率 {{row.motor[3].value}}</span>
            </td>
            <td>
              <b>{{row.gear[0].value}}<template v-if="row.gearName"> · {{row.gearName}}</template></b>
              <span>输入 {{row.gear[1].value}}</span>
              <span>{{torquePair('输出额定',row.gear[2].value,'峰值',row.gear[3].value)}}</span>
            </td>
            <td class="ms-verification">
              <div v-for="group in row.results" :key="group.label" class="ms-check-list" :class="group.tone" role="group" :aria-label="group.label">
                <b>{{group.label}}</b>
                <span v-for="check in group.checks" :key="check.label" :title="check.label+' · '+check.need+' / '+check.limit">
                  {{checkText(check)}}
                </span>
              </div>
              <small v-if="!row.results.length">{{isDemand(study)?'需求计算':'暂无明确限值'}}</small>
            </td>
          </tr>
        </tbody>
      </table>
    </div>
    <details v-if="allChecks.length">
      <summary>逐轴校核依据</summary>
      <div class="gs-scroll ms-detail-scroll" tabindex="0" role="region" aria-label="逐项校核明细">
      <table class="ms-checks" aria-label="各轴及整机校核明细" data-pdm-column-layout="custom" data-pdm-min-width="650">
        <thead><tr><th scope="col">轴</th><th scope="col">校核项</th><th scope="col">需求</th><th scope="col">限值</th><th scope="col">判定</th></tr></thead>
        <tbody>
          <tr v-for="check in allChecks" :key="JSON.stringify([check.axis,check.label,check.need,check.limit])">
            <td>{{check.axis}}</td>
            <th scope="row">{{check.label}}</th>
            <td>{{check.need}}</td>
            <td>{{check.limit}}</td>
            <td :class="{over:check.state==='超限'}">{{check.state==='超限'?'未通过':'通过'}}<template v-if="check.ratio!=null"> · {{fmt(check.ratio*100,2)}}%</template></td>
          </tr>
        </tbody>
      </table>
      </div>
    </details>
    <details v-if="references.length" class="ms-reference-details">
      <summary>参考</summary>
      <small>参考随工况更新，仅供选型参考。</small>
      <div class="gs-scroll ms-detail-scroll" tabindex="0" role="region" aria-label="逐轴参考明细">
        <table class="ms-checks" aria-label="各轴及整机参考" data-pdm-column-layout="custom" data-pdm-min-width="500">
          <thead><tr><th scope="col">轴</th><th scope="col">项目</th><th scope="col">参考值</th><th scope="col">来源</th></tr></thead>
          <tbody><tr v-for="(reference,i) in references" :key="i">
            <td>{{reference.axis}}</td><th scope="row">{{reference.label}}</th>
            <td :class="{pending:reference.insufficient}">{{reference.value}}<template v-if="reference.insufficient"> · 参考不足</template></td>
            <td>{{reference.source}}</td>
          </tr></tbody>
        </table>
      </div>
    </details>
  </section>
</template>
<style scoped>
.ms-main-results{min-width:660px;table-layout:fixed}
.ms-main-results th:first-child{width:6%}
.ms-main-results th:last-child{width:34%}
.ms-main-results td,.ms-checks td{padding:5px 6px;line-height:1.45}
.ms-main-results td :is(span,small){display:block}
.ms-check-list{display:flex;flex-wrap:wrap;justify-content:center;column-gap:8px}
.ms-check-list span{max-width:100%}
.ms-check-list b{white-space:nowrap}
.ms-checks{min-width:650px}
.ms-checks thead{position:sticky;top:0;z-index:1;background:var(--pdm-surface)}
.ms-checks thead th:first-child,.ms-checks thead th:nth-child(5){width:5em}
.ms-reference-details .ms-checks{min-width:500px}
.ms-detail-scroll{max-height:clamp(180px,40vh,420px)}
.ms-fit .over{color:var(--pdm-danger)}
.ms-fit .pending{color:var(--pdm-orange)}
</style>
