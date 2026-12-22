<script setup lang="ts">
import {motionReference,type EntryGuide} from '../designTools/motionEntry'
import {computed} from 'vue'
import {axisCheckVerdict,fmt,isLimitFailure,machineCheckVerdict,titleOf,type MotionStudy,type MotionResult} from '../designTools/motion'
import {components,quantity} from '../designTools/motionSizing'
import {basicFields,forceFields,loadFields,otherFields,dualFields,transmission,unitLabels,paramsOf,paramLabel} from '../designTools/motionFields'
import {isDemand,calculationLabel,demandFields,demandNotes} from '../designTools/motionDemand'
import {motionRequirements} from '../designTools/motionRequirements'
import CalculatorPrintFrame from './CalculatorPrintFrame.vue'
import MotionScrew from './MotionScrew.vue'
import {isScrewField,isScrewCheck} from '../designTools/motionScrew'
import MotionPlot from './MotionPlot.vue'
const props=defineProps<{guide?:EntryGuide;study:MotionStudy;result:MotionResult;report:boolean;printing:boolean;documentNumber:string}>()
const info=computed(()=>{
  const s=props.study
  return [['项目编号',s.project],['项目名称',s.projectName],['客户名称',s.customer],['产品名称',s.product],
    ['方案名称',s.item],['选型日期',s.date],['编制人',s.tester],['计算方式',calculationLabel(s)]]
})
const axes=computed(()=>props.result.axes.map(k=>{
  const r=props.result.byAxis[k]
  const checks=r.checks.filter(check=>!isScrewCheck(check)).map(check=>{
    if(isLimitFailure(check))return {...check,status:'未通过'}
    if(check.state==='满足')return {...check,status:'通过'}
    const ref=motionReference(props.study,k,check,props.guide)
    return {...check,status:ref.insufficient?'参考不足':'参考',limit:ref.value+' · '+ref.source}
  })
  return {k,a:props.study.axes[k],r,checks,verdict:axisCheckVerdict(r.checks)}
}))
const demand=computed(()=>isDemand(props.study))
const notes=computed(()=>demand.value?demandNotes(props.study,props.result):props.result.warnings)
const parts=computed(()=>demand.value?[]:axes.value.flatMap(({k,a})=>components(a).map(({product:p,key})=>({
  k,p,label:unitLabels[key],qty:quantity(props.study,k,key),params:paramsOf(p).filter(v=>!isScrewField(v)&&p.params[v]!=null)
}))))
</script>
<template>
<CalculatorPrintFrame :printing="printing" :company="study.company" title="运动选型分析报告" :meta="[study.project,study.product,study.item]" :document-number="documentNumber">
  <article class="ct-paper ms-report">
    <section v-if="report" class="gs-panel">
      <div class="gs-line"><h3>{{printing?'项目及方案信息':'运动选型分析报告'}}</h3><small v-if="!printing">{{documentNumber}}</small></div>
      <div class="gs-info"><div v-for="[label,v] in info" :key="label">{{label}}　<b>{{v||'—'}}</b></div></div>
    </section>
    <section class="gs-panel">
      <h3>{{demand?'选型参数':'已有方案校核 · '+machineCheckVerdict(study,result)}}　{{study.mode}} · {{study.drive}} · {{study.profile}}</h3>
      <div class="gs-info">
        <div>动作总时长　<b>{{fmt(result.cycle,3)}} s</b></div>
        <div v-if="!demand">部件合计　<b>{{result.cost==null?'价格待补':fmt(result.cost)+' 元'}}</b></div>
        <div v-for="[key,label] in [...loadFields,...otherFields,...dualFields(study)]" :key="key">{{label}}　<b>{{study[key]}}</b></div>
      </div>
      <p v-for="w in notes" :key="w" class="ms-alert">{{w}}</p>
      <p v-if="demand">各轴按动作序列计算。扭矩、推力和载荷计入安全系数，曲线显示原始工况。导程、传动比、效率、质量与惯量按输入估算。选型后用实际部件和厂家曲线复核，另查安装接口、寿命与制动条件。</p>
      <p v-else>按所列动作初选，每台电机独立计算。扭矩、推力、载荷等校核需求计入安全系数，运动曲线和下表列出原始估算。参考值仅供初筛，未核对的样本、接口和轴身估算均不作为实物限值。</p>
      <div v-if="!demand" class="gs-scroll"><table aria-label="各轴计算结果">
        <thead><tr><th>轴</th><th>移动 kg</th><th>速度 mm/s</th><th>推力 N</th><th>转速 rpm</th><th>峰值 N·m</th><th>有效 N·m</th><th>保持 N·m</th><th>回馈 J</th><th>校核</th></tr></thead>
        <tbody><tr v-for="{k,r,verdict} in axes" :key="k"><th>{{k}}</th><td>{{fmt(r.mass)}}</td><td>{{fmt(r.speed)}}</td><td>{{fmt(r.force)}}</td>
          <td>{{fmt(r.rpm,0)}}</td><td>{{fmt(r.peak,3)}}</td><td>{{fmt(r.rms,3)}}</td><td>{{fmt(r.hold,3)}}</td><td>{{fmt(r.regen)}}</td><td>{{verdict}}</td></tr></tbody>
      </table></div>
      <p v-if="study.drive!=='单列驱动'">双列最大支反力（分别取最不利位置）　{{result.byAxis.X.sideLoads.map(n=>fmt(n)+' N').join(' / ')}}　单电机最大负担 {{fmt(result.byAxis.X.share*100)}}%</p>
    </section>
    <section v-if="!demand" class="gs-panel">
      <h3>部件清单 · 直连时省略减速机</h3>
      <div class="gs-scroll"><table aria-label="部件清单">
        <thead><tr><th>轴</th><th>部件</th><th>品牌</th><th>系列</th><th style="width:25%">型号</th><th>数量</th><th>单重 kg</th><th>长度 mm</th><th>单价 元</th></tr></thead>
        <tbody><tr v-for="{k,p,label,qty} in parts" :key="k+label">
          <th>{{k}}</th><td>{{label}}</td><td>{{p.brand||'—'}}</td><td>{{p.series||'—'}}</td><td>{{p.model||'手填参数'}}</td>
          <td>{{qty}}</td><td>{{p.params.mass??'—'}}</td><td>{{p.params.length??'—'}}</td><td>{{p.params.cost??'—'}}</td>
        </tr></tbody>
      </table></div>
    </section>
    <template v-if="demand">
      <section v-for="{k,a,r} in axes" :key="k" class="gs-panel" style="break-inside:auto">
        <h3>{{k}} 轴选型参数 · {{transmission[a.kind]}} · 移动质量 {{fmt(r.mass)}} kg · {{r.motors}} 台电机</h3>
        <div class="gs-scroll">
          <table :aria-label="k+' 轴选型参数'" class="ms-demand-table" data-pdm-column-layout="custom" data-pdm-min-width="610">
            <colgroup><col style="width:10%"><col style="width:18%"><col style="width:22%"><col></colgroup>
            <thead><tr><th>部件</th><th>参数</th><th>需求或试算值</th><th>依据与复核事项</th></tr></thead>
            <tbody v-for="group in motionRequirements(study,result,k)" :key="group.part">
              <tr v-for="(it,i) in group.items" :key="it.label">
                <th v-if="!i" :rowspan="group.items.length">{{group.part}}</th>
                <td>{{it.label}}</td><td><b>{{it.value}}</b></td><td>{{it.detail}}</td>
              </tr>
            </tbody>
          </table>
        </div>
        <MotionScrew v-if="a.kind==='screw'" :product="a.actuator" :stroke="a.stroke" :output="r"/>
        <div v-if="report" class="gs-info">
          <div v-for="[key,label] in [...basicFields,...forceFields]" :key="key">{{label}}　<b>{{fmt(a[key],10)}}</b></div>
          <div v-for="{p,field,label} in demandFields(a)" :key="label">{{label}}　<b>{{p.params[field]??'—'}}</b></div>
        </div>
      </section>
    </template>
    <div v-if="report" class="gs-layout gs-results">
      <MotionPlot v-for="kind in (['speed','torque','power','gantt'] as const)" :key="kind" :study="study" :result="result" :kind="kind" :printing="printing"/>
    </div>
    <section v-for="{k,r,a,checks,verdict} in (demand?[]:axes)" :key="k" class="gs-panel" style="break-inside:auto">
      <h3>{{k}} 轴 · {{transmission[a.kind]}} · {{verdict}}</h3>
      <div class="gs-info">
        <div v-for="[key,label] in [...basicFields,...forceFields]" :key="key">{{label}}　<b>{{fmt(a[key],10)}}</b></div>
        <div>折算负载惯量 kg·m²　<b>{{fmt(r.inertia,7)}}</b></div>
        <div>峰值机械功率 W　<b>{{fmt(r.power)}}</b></div>
      </div>
      <MotionScrew v-if="a.kind==='screw'" :product="a.actuator" :stroke="a.stroke" :output="r"/>
      <div class="gs-scroll"><table :aria-label="k+' 轴校核'">
        <thead><tr><th>校核项</th><th>需求或依据</th><th>参数或限值</th><th>结论</th></tr></thead>
        <tbody><tr v-for="c in checks" :key="c.label">
          <th>{{c.label}}</th><td>{{c.need}}</td><td>{{c.limit}}</td><td :class="{'is-danger':c.status==='未通过','ms-alert':c.status==='参考不足'}"><b>{{c.status}}</b></td>
        </tr></tbody>
      </table></div>
    </section>
    <section v-if="report" class="gs-panel" style="break-inside:auto">
      <h3>动作序列 · 绝对目标位置</h3>
      <div class="gs-scroll"><table aria-label="动作时序">
        <thead><tr><th>序号</th><th>动作</th><th v-for="k in result.axes" :key="k">{{k}} mm</th><th>负载</th><th>移动 s</th><th>停留 s</th><th>累计 s</th></tr></thead>
        <tbody><tr v-for="(st,i) in result.stages" :key="i"><th>{{i+1}}</th><td>{{st.name}}</td><td v-for="k in result.axes" :key="k">{{study.steps[i].target[k]}}</td>
          <td>{{st.loaded?'带载':'空载'}}</td><td>{{fmt(st.end-st.start-st.wait,3)}}</td><td>{{st.wait}}</td><td>{{fmt(st.end,3)}}</td>
        </tr></tbody>
      </table></div>
    </section>
    <template v-if="report">
      <section v-for="{p,k,label,params} in parts" :key="k+label" class="gs-panel">
        <h3>{{k}} 轴{{label}} · {{titleOf(p)}}</h3>
        <div class="gs-info"><div v-for="key in params" :key="key">{{paramLabel(p,key)}}　<b>{{p.params[key]}}</b></div></div>
        <p>参数来源　{{p.source||'未填写'}}</p>
      </section>
      <section v-if="study.notes" class="gs-panel"><h3>选型备注</h3><p style="white-space:pre-wrap">{{study.notes}}</p></section>
    </template>
  </article>
</CalculatorPrintFrame>
</template>
<style scoped>
.ms-report{overflow-wrap:anywhere}
.ms-alert{color:var(--pdm-orange)}
.ms-report .gs-scroll{min-width:0}
.ms-report .ms-demand-table tbody{break-inside:avoid}
.ms-report .ms-demand-table td{padding:4px 6px;line-height:1.45}
@media screen{.gs-report:not(.cycle-time-print) .ms-report table{min-width:610px}}
</style>
