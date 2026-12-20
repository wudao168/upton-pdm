<script setup lang="ts">
import { computed,ref } from 'vue'
import { cycleExceedsTarget,fmt,titleOf,type MotionStudy,type MotionResult } from '../designTools/motion'
import { isDemand } from '../designTools/motionDemand'
import type { EntryField,EntryGuide } from '../designTools/motionEntry'
import { motionRequirements } from '../designTools/motionRequirements'
import { motionRisks } from '../designTools/motionRisk'
import { defaultReferenceRpm } from '../designTools/motionAdvice'
import type { Controls } from '../designTools/motionVerification'

const props=defineProps<{study:MotionStudy;result:MotionResult;guide?:EntryGuide;controls:Controls;compact?:boolean}>()
const emit=defineEmits<{locate:[field:EntryField]}>()
const details=ref<HTMLElement>()
const motorLoadLabels=new Map([
  ['周期有效扭矩','有效扭矩'],['电机峰值扭矩','峰值扭矩'],['最高转速','转速'],
])
function torquePair(firstLabel:string,first:string,secondLabel:string,second:string){
  const unit=' N·m'
  const sharedUnit=first.endsWith(unit)&&second.endsWith(unit)
  return firstLabel+' '+(sharedUnit?first.slice(0,-unit.length):first)+' · '+secondLabel+' '+second
}
function valuePair(need:string,limit:string){
  const unit=limit.match(/ (?:N·m|rpm)$/)?.[0]
  return (unit&&need.endsWith(unit)?need.slice(0,-unit.length):need)+' / '+limit
}
const late=computed(()=>cycleExceedsTarget(props.result.cycle,props.study.target))
const risks=computed(()=>motionRisks(props.study,props.result))
const systemChecks=computed(()=>{
  const checks=risks.value.filter(r=>r.axis==='整机')
  if(late.value||!props.study.target)return checks
  return [{label:'整机节拍',need:fmt(props.result.cycle,3)+' s',limit:fmt(props.study.target,3)+' s',state:'满足',advice:''},...checks]
})
const rows=computed(()=>props.result.axes.map(axis=>{
  const {study,result,guide}=props
  const x=result.byAxis[axis]
  const demand=isDemand(study)
  const groups=motionRequirements(study,result,axis,props.controls[axis].referenceRpm || defaultReferenceRpm)
  const [motor,,gear]=groups
  const axisRisks=risks.value.filter(r=>r.axis===axis)
  const motorLoad:{label:string;ratio?:number;over:boolean}[]=[]
  const motorValues:{label:string;values:string;state:string}[]=[]
  const checks=x.checks.map(c=>{
    const label=motorLoadLabels.get(c.label)
    if(label&&!demand)motorLoad.push({label,ratio:c.ratio,over:c.state==='超限'})
    if(label)motorValues.push({label,values:valuePair(c.need,c.limit==='缺参数'?'待填限值':c.limit),state:c.state})
    const reason=axisRisks.find(r=>r.label===c.label)
    const field=guide?.locate(axis,c.label)
    const limit=guide?.limitText(axis,c.label,c.limit).replace(/^需手填/,'样本值可补录')??c.limit
    return {...c,limit,field,advice:reason?.advice,display:guide?.checkState(axis,c)??c.state}
  })
  const highestLoad=Math.max(...motorLoad.map(item=>item.ratio??-1))
  return {axis,x,motor:motor.items,gear:gear.items,motorValues,
    motorLoad:highestLoad>=0||motorLoad.some(item=>item.over)?motorLoad:[],highestLoad,
    motorName:x.motor.model&&!demand?titleOf(x.motor):'',
    gearName:x.gear?.model&&!demand?titleOf(x.gear):'',
    checks,extra:axisRisks.filter(r=>!x.checks.some(c=>c.label===r.label))}
}))

function showDetails(){
  const region=details.value
  if(!region)return
  region.scrollIntoView({block:'start'})
  region.focus({preventScroll:true})
}
</script>

<template>
  <section class="gs-panel ms-fit" aria-label="电机与减速机选型结果">
    <div class="gs-line">
      <h3>电机与减速机选型结果</h3>
      <button type="button" class="pdm-secondary-action ms-show-checks" @click="showDetails">查看明细</button>
      <b :class="{over:late}">节拍 {{fmt(result.cycle,3)}} s<template v-if="study.target"> / {{fmt(study.target,3)}} s · {{late?'超出目标':'达到目标'}}</template></b>
    </div>
    <div class="gs-scroll">
      <table class="ms-main-results" aria-label="各轴电机与减速机需求" data-pdm-column-layout="custom" data-pdm-min-width="660">
        <thead><tr><th scope="col">轴</th><th scope="col">电机（每台）</th>
          <th scope="col" class="ms-load-col" title="每台电机的工况需求除以对应限值，有效和峰值扭矩已计入安全系数。">电机负载率</th>
          <th scope="col">减速机（每台）</th><th scope="col">电机需求 / 限值</th></tr></thead>
        <tbody>
          <tr v-for="row in rows" :key="row.axis">
            <th scope="row">{{row.axis}}</th>
            <td>
              <b>{{row.motorName || row.x.motors+' 台 · 电机需求'}}</b>
              <span>{{torquePair('峰值',row.motor[1].value,'有效',row.motor[0].value)}}</span>
              <span :title="row.motor[3].detail">最高 {{row.motor[2].value}} · 功率 {{row.motor[3].value}}</span>
            </td>
            <td class="ms-motor-load">
              <span v-for="item in row.motorLoad" :key="item.label" :class="{over:item.over, 'ms-load-highest':item.ratio===row.highestLoad}">
                {{item.label}} {{item.ratio==null?(item.over?'超限':'待填'):fmt(item.ratio*100,2)+'%'}}
              </span>
              <small v-if="!row.motorLoad.length" class="pending">待填电机限值</small>
            </td>
            <td>
              <b>{{row.gear[0].value}}<template v-if="row.gearName"> · {{row.gearName}}</template></b>
              <span>输入 {{row.gear[1].value}}</span>
              <span>{{torquePair('输出额定',row.gear[2].value,'峰值',row.gear[3].value)}}</span>
            </td>
            <td>
              <span v-for="item in row.motorValues" :key="item.label" :class="{over:item.state==='超限',pending:item.state==='待核实'}">
                {{item.label}} {{item.values}}
              </span>
            </td>
          </tr>
        </tbody>
      </table>
    </div>
    <h3 class="ms-detail-title">逐项校核</h3>
    <div ref="details" class="gs-scroll ms-detail-scroll" tabindex="0" role="region" aria-label="逐项校核明细">
      <table class="ms-checks" aria-label="各轴及整机校核明细" data-pdm-column-layout="custom" data-pdm-min-width="650">
        <thead><tr><th scope="col">校核项</th><th scope="col">需求或依据</th><th scope="col">限值或参考值</th><th scope="col">判定</th><th scope="col">处理说明</th></tr></thead>
        <tbody v-for="row in rows" :key="row.axis" :aria-label="row.axis+' 轴'">
            <tr class="ms-check-group">
              <th scope="rowgroup" colspan="5">{{row.axis}} 轴 · 最大移动质量 {{fmt(row.x.mass)}} kg · {{row.x.motors}} 台电机 · 安全系数 {{study.safety}}</th>
            </tr>
            <tr v-for="check in row.checks" :key="check.label">
              <th scope="row">{{check.label}}</th>
              <td>{{check.need}}</td>
              <td>{{check.limit}}</td>
              <td :class="{over:check.display==='超限',pending:check.display!=='超限'&&check.display!=='满足'}">{{check.display}}</td>
              <td>{{check.advice || '—'}}
                <button v-if="check.field&&!compact" class="pdm-text-action ms-jump" @click="emit('locate',check.field)">查看输入</button>
              </td>
            </tr>
            <tr v-for="warning in row.extra" :key="warning.label+warning.need">
              <th scope="row">{{warning.label}}</th><td>{{warning.need}}</td><td>{{warning.limit}}</td>
              <td class="pending">{{warning.state}}</td><td>{{warning.advice}}</td>
            </tr>
        </tbody>
        <tbody v-if="systemChecks.length" aria-label="整机">
          <tr class="ms-check-group"><th scope="rowgroup" colspan="5">整机</th></tr>
          <tr v-for="check in systemChecks" :key="check.label+check.need">
            <th scope="row">{{check.label}}</th><td>{{check.need}}</td><td>{{check.limit}}</td>
            <td :class="{over:check.state==='超限',pending:check.state==='待核实'}">{{check.state}}</td><td>{{check.advice || '—'}}</td>
          </tr>
        </tbody>
      </table>
    </div>
  </section>
</template>
<style scoped>
.ms-main-results{min-width:660px;table-layout:fixed}
.ms-main-results th:first-child{width:6%}
.ms-main-results .ms-load-col{width:16%}
.ms-main-results th:last-child{width:22%}
.ms-main-results td,.ms-checks td{padding:5px 6px;line-height:1.45}
.ms-main-results td :is(span,small){display:block}
.ms-motor-load span{white-space:nowrap}
.ms-motor-load .ms-load-highest{font-weight:700}
.ms-show-checks{margin-left:auto}
.ms-checks{min-width:650px}
.ms-checks thead{position:sticky;top:0;z-index:1;background:var(--pdm-surface)}
.ms-checks th:nth-child(4){width:5em}
.ms-checks th:last-child:not([colspan]){width:32%}
.ms-checks th[scope='rowgroup']{text-align:left;color:var(--pdm-text)}
.ms-check-group th{background:var(--pdm-surface-muted,var(--pdm-surface))}
.ms-detail-title{margin-top:6px}
.ms-detail-scroll{max-height:clamp(180px,40vh,420px)}
.ms-fit .ms-jump{width:auto;height:auto;white-space:normal;color:var(--pdm-theme-accent)}
.ms-fit .over{color:var(--pdm-danger)}
.ms-fit .pending{color:var(--pdm-orange)}
</style>
