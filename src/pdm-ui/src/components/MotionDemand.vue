<script setup lang="ts">
import {computed} from 'vue'
import {cycleExceedsTarget,fmt,type MotionStudy,type MotionResult} from '../designTools/motion'
import {motionRequirements} from '../designTools/motionRequirements'
import {demandNotes,transmissionText} from '../designTools/motionDemand'

const props=defineProps<{study:MotionStudy;result:MotionResult;simulation:boolean}>()
defineEmits<{details:[]}>()
const rows=computed(()=>props.result.axes.map(k=>{
  const x=props.result.byAxis[k], input=props.study.axes[k]
  const [motor,drive,gear]=motionRequirements(props.study,props.result,k)
  const find=(label:string,group=motor)=>group.items.find(i=>i.label===label)?.value??'待核实'
  return {k,x,outputRated:find('额定输出扭矩',gear),outputPeak:find('峰值输出扭矩',gear),drive,transmission:transmissionText(input),peak:find('峰值扭矩').replace('≥ ','').replace(' N·m',''),
    torque:find('额定扭矩'),rpm:find('最高转速'),power:find('额定功率参考')}
}))
const notes=computed(()=>demandNotes(props.study,props.result))
const late=computed(()=>cycleExceedsTarget(props.result.cycle,props.study.target))
</script>
<template>
  <div class="gs-line ms-scope">
    <h3>选型参数 · 按运动需求计算</h3>
    <small>扭矩、推力和载荷含安全系数 {{study.safety}}，仿真曲线显示原始工况</small>
    <button class="pdm-secondary-action" @click="$emit('details')">全部参数</button>
  </div>
  <div class="gs-entry ms-cards">
    <div class="gs-metrics" :class="{'ms-three-axes':rows.length===3}" aria-label="各轴参数需求">
      <article v-for="{k,x,peak,torque,rpm} in rows" :key="k" class="pdm-stat-card ms-axis-card">
        <span>{{k}} 轴峰值扭矩</span>
        <strong>{{peak}}<small v-if="x.speed>0&&x.peak>0"> N·m / 台</small></strong>
        <small>额定扭矩 {{torque}}</small>
        <div class="ms-load">最高转速 <b>{{rpm}}</b></div>
      </article>
      <article v-if="rows.length===1" class="pdm-stat-card">
        <span>{{rows[0].drive.part}} · {{rows[0].drive.items[0].label}}</span>
        <strong>{{rows[0].drive.items[0].value.replace('≥ ','').replace(' N','')}}<small v-if="rows[0].drive.items[0].value.endsWith(' N')"> N</small></strong>
        <small>{{rows[0].transmission}}</small>
      </article>
      <article class="pdm-stat-card" :class="{'is-danger':late}">
        <span>整机节拍</span><strong>{{fmt(result.cycle,3)}}<small> s</small></strong>
        <small>{{study.target?'目标 '+study.target+' s':'未设目标'}}</small>
        <div class="ms-load">{{study.steps.length}} 个动作 <b>{{late?'超出目标':study.target?'达到目标':'含停留时间'}}</b></div>
      </article>
    </div>
  </div>
  <section v-if="!simulation" class="gs-panel">
    <div class="gs-line"><h3>选型参数概览</h3><small>电机按每台、传动件按每列列出</small></div>
    <div class="gs-scroll">
      <table aria-label="选型参数概览" data-pdm-column-layout="custom" data-pdm-min-width="620" style="min-width:620px">
        <colgroup><col style="width:8%"><col style="width:30%"><col style="width:35%"><col></colgroup>
        <thead><tr><th>轴</th><th>电机</th><th>丝杠 / 同步带</th><th>减速机</th></tr></thead>
        <tbody><tr v-for="{k,x,drive,outputRated,outputPeak,transmission,power} in rows" :key="k">
          <th>{{k}}</th>
          <td><b>{{x.motors}} 台 · 功率参考 {{power}}</b><br>参考转速 {{x.motor.params.ratedRpm}} rpm</td>
          <td><b>{{drive.part}} · {{drive.items[0].label}} {{drive.items[0].value}}</b><br>{{transmission}}</td>
          <td v-if="x.gear"><b>额定输出 {{outputRated}}</b><br>峰值输出 {{outputPeak}}</td>
          <td v-else>直连</td>
        </tr></tbody>
      </table>
    </div>
    <small>额定功率按周期有效扭矩和参考转速估算。选定型号后请按实际质量、惯量和扭矩转速曲线复核。</small>
    <details v-if="notes.length" open class="md-notes">
      <summary>工况提醒 · {{notes.length}} 项</summary>
      <div v-for="note in notes" :key="note">{{note}}</div>
    </details>
  </section>
</template>
<style scoped>
.gs-panel table td{padding:6px 4px;line-height:1.6}
.md-notes{color:var(--pdm-orange);line-height:1.6}
</style>
