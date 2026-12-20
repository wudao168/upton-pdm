<script setup lang="ts">
import { fmt,type Axis } from '../designTools/motion'
import type { GearRatioComparison } from '../designTools/motionGearRatio'

defineProps<{ comparison?:GearRatioComparison; running:boolean; error:string }>()
const emit=defineEmits<{ apply:[axis:Axis,ratio:number] }>()
</script>

<template>
  <section class="gs-panel gs-stack ms-ratio-trial" aria-label="减速比试算">
    <div class="gs-line">
      <h3>减速比试算</h3>
      <small v-if="comparison">{{comparison.target?'整机目标 '+fmt(comparison.target,3)+' s':'未设置目标节拍'}}</small>
    </div>
    <p v-if="running" role="status">正在按已选传动和运动工况试算常用减速比。</p>
    <p v-else-if="error||comparison?.error" role="alert">{{error||comparison?.error}}</p>
    <template v-else-if="comparison">
      <small>按单台电机列出需求。未填写速度或单程时间时，按电机额定或参考转速计算。</small>
      <small v-if="comparison.axes.length>1">每组试算中，其他待选轴暂按 {{comparison.otherRatio}}∶1，已确认的轴按实际输入计算。</small>
      <section v-for="row in comparison.axes" :key="row.axis" class="gs-stack">
        <h4>{{row.axis}} 轴</h4>
        <div class="gs-scroll">
          <table :aria-label="row.axis+' 轴常用减速比试算'" data-pdm-column-layout="custom" data-pdm-min-width="570">
            <colgroup><col style="width:12%"><col style="width:13%"><col style="width:27%">
              <col style="width:15%"><col style="width:23%"><col style="width:10%"></colgroup>
            <thead>
              <tr><th scope="col">减速比</th><th scope="col">参考功率</th><th scope="col">有效 / 峰值扭矩</th>
                <th scope="col">最高转速</th><th scope="col">整机节拍</th><th scope="col">操作</th></tr>
            </thead>
            <tbody>
              <tr v-for="option in row.rows" :key="option.ratio">
                <th scope="row">{{option.ratio}}∶1</th>
                <template v-if="option.performance">
                  <td>{{option.performance.power}}</td>
                  <td>{{option.performance.rated}} / {{option.performance.peak}}</td>
                  <td>{{option.performance.rpm}}</td>
                  <td>
                    <b>{{fmt(option.performance.cycle,3)}} s</b>
                    <small :class="{'ms-ratio-warning':['节拍超时','已知限值超限','参考不足'].includes(option.performance.state)}">{{option.performance.state}}</small>
                    <details v-if="option.performance.details.length" class="ms-ratio-limits">
                      <summary>限制项</summary>
                      <small v-for="detail in option.performance.details" :key="detail">{{detail}}</small>
                    </details>
                  </td>
                  <td><button class="pdm-text-action" :aria-label="'应用 '+row.axis+' 轴 '+option.ratio+'∶1'"
                    @click="emit('apply',row.axis,option.ratio)">应用</button></td>
                </template>
                <td v-else colspan="5">{{option.error}}</td>
              </tr>
            </tbody>
          </table>
        </div>
      </section>
    </template>
  </section>
</template>

<style scoped>
.ms-ratio-trial,.ms-ratio-trial .gs-stack{gap:6px}
.ms-ratio-trial :is(p,h4){margin:0}
.ms-ratio-trial h4{font-size:var(--pdm-font-size-heading)}
.ms-ratio-trial table{width:100%;min-width:570px}
.ms-ratio-trial td{padding:4px 3px}
.ms-ratio-trial td small{display:block}
.ms-ratio-trial td .ms-ratio-warning{color:var(--pdm-orange)}
.ms-ratio-trial .ms-ratio-limits{font-size:var(--pdm-font-size-caption)}
.ms-ratio-trial td button{color:var(--pdm-theme-accent)}
</style>
