<script setup lang="ts">
import { computed } from 'vue'
import { cycleExceedsTarget, fmt } from '../designTools/motion'
import type { MotionOptimization } from '../designTools/motionOptimize'

const props = defineProps<{ preview?:MotionOptimization; running:boolean; error:string }>()
const emit = defineEmits<{ apply:[]; combine:[] }>()
const targetMissed = computed(() => !!props.preview && cycleExceedsTarget(props.preview.cycle,props.preview.target))
const combinationMissed = computed(() => !!props.preview?.combination && cycleExceedsTarget(props.preview.combination.cycle,props.preview.target))
const counts = (issues: MotionOptimization['issues']) => {
  const exceeded = issues.filter(i => !i.reference).length
  return exceeded + ' 项超限 · ' + (issues.length - exceeded) + ' 项参考不足'
}
const labels = { speed: '速度 mm/s', accel: '加速度 m/s²', decel: '减速度 m/s²' }
</script>

<template>
  <section class="gs-panel gs-stack ms-optimization" aria-label="工况优化建议">
    <div class="gs-line">
      <h3>工况优化建议</h3>
      <button v-if="preview?.changes.length" data-pdm-primary @click="emit('apply')">确认应用</button>
    </div>
    <p v-if="running" role="status">正在试算各轴速度和加减速，请稍候。</p>
    <p v-else-if="error" role="alert">{{error}}</p>
    <div v-else-if="preview" class="gs-stack ms-optimization-details">
      <p v-if="preview.changes.length">
        节拍 <b>{{fmt(preview.beforeCycle,3)}} → {{fmt(preview.cycle,3)}} s</b>
        <span v-if="preview.target">　目标 {{fmt(preview.target,3)}} s</span>
      </p>
      <p v-else-if="!preview.issues.length&&!targetMissed">当前工况已满足已知限值和目标节拍。</p>
      <p v-else>在现有部件和动作要求下，未找到能改善当前结果的速度与加减速组合。</p>
      <p v-if="preview.changes.length">校核结果由 {{counts(preview.beforeIssues)}} 变为 <b>{{counts(preview.issues)}}</b>。</p>
      <p v-if="targetMissed" class="ms-optimization-warning">试算节拍 {{fmt(preview.cycle,3)}} s，仍高于目标 {{fmt(preview.target,3)}} s。</p>
      <div v-if="preview.changes.length" class="gs-scroll">
        <table aria-label="工况调整前后" data-pdm-column-layout="custom">
          <thead><tr><th>轴</th><th v-for="label in labels" :key="label">{{label}}</th></tr></thead>
          <tbody><tr v-for="row in preview.changes" :key="row.axis">
            <th>{{row.axis}}</th><td v-for="(_, key) in labels" :key="key"><span v-if="row.before[key]!==row.after[key]">{{fmt(row.before[key],4)}} → </span><b>{{fmt(row.after[key],4)}}</b></td>
          </tr></tbody>
        </table>
      </div>
      <ul v-if="preview.issues.length" class="ms-optimization-warning">
        <li v-for="issue in preview.issues" :key="issue.axis+issue.label+issue.reference">{{issue.axis}} 轴 · {{issue.label}} {{issue.reference?'参考不足':'超限'}}</li>
      </ul>
      <small v-if="preview.changes.length">「确认应用」采用上表工况，动作和目标节拍沿用当前方案。</small>
      <section v-if="preview.combination" class="gs-stack ms-deadline ms-combination" aria-label="部件组合试算">
        <div class="gs-line">
          <h4>部件组合试算</h4>
          <button data-pdm-primary @click="emit('combine')">应用组合</button>
        </div>
        <p>组合节拍 <b>{{fmt(preview.combination.cycle,3)}} s</b><template v-if="preview.target"> / 目标 {{fmt(preview.target,3)}} s
          <b :class="{'ms-optimization-warning':combinationMissed}">　{{combinationMissed?'仍高于目标':'达到目标节拍'}}</b></template>
        </p>
        <p v-if="preview.combination.issues.length">{{counts(preview.combination.issues)}}</p>
        <p v-else>已知限值内</p>
        <article v-for="row in preview.combination.axes" :key="row.axis" class="gs-stack ms-deadline-axis">
          <h5>{{row.axis}} 轴</h5>
          <p v-for="description in row.description" :key="description">{{description}}</p>
          <small>速度 {{fmt(row.after.speed,3)}} mm/s · 加减速 {{fmt(row.after.accel,3)}} / {{fmt(row.after.decel,3)}} m/s²</small>
        </article>
        <ul v-if="preview.combination.issues.length" class="ms-optimization-warning" aria-label="组合剩余超限">
          <li v-for="issue in preview.combination.issues" :key="issue.axis+issue.label+issue.reference">
            {{issue.axis}} 轴 · {{issue.label}} {{issue.reference?'参考不足':'超限'}}<template v-if="issue.need&&issue.limit">，需求 {{issue.need}}，限值 {{issue.limit}}</template>
          </li>
        </ul>
        <details v-if="preview.combination.pending||preview.combination.assumptions.length" class="ms-combination-review" aria-label="组合校核依据">
          <summary>组合校核依据</summary>
          <p v-for="note in preview.combination.assumptions" :key="note"><small>{{note}}</small></p>
          <small>已知规格和工况计算值自动带出。涉及参考值的项目，请对照所选部件的样本或装配图确认。</small>
          <section v-for="row in preview.combination.review" :key="row.axis"
            class="gs-stack ms-deadline-axis" :aria-label="row.axis+' 轴待核实'">
            <h5>{{row.axis}} 轴 · {{row.checks.length}} 项待核实</h5>
            <div v-if="row.checks.length" class="gs-scroll">
              <table class="ms-review-table" :aria-label="row.axis+' 轴待核实明细'" data-pdm-column-layout="custom">
                <thead><tr><th scope="col">校核项</th><th scope="col">已带出或计算</th><th scope="col">须人工确认</th></tr></thead>
                <tbody>
                  <tr v-for="check in row.checks" :key="check.label">
                    <th scope="row">{{check.label}}</th>
                    <td>{{check.calculated.join(' · ') || '待提供部件资料'}}</td>
                    <td>{{check.confirmation}}</td>
                  </tr>
                </tbody>
              </table>
            </div>
          </section>
        </details>
      </section>
      <section v-if="preview.deadline" class="gs-stack ms-deadline" aria-label="节拍瓶颈与选型建议">
        <h4>节拍瓶颈与选型建议</h4>
        <p v-if="preview.deadline.message" class="ms-optimization-warning">{{preview.deadline.message}}</p>
        <template v-else>
          <small>固定停留 {{fmt(preview.deadline.wait,3)}} s，运动时间预算 {{fmt(preview.deadline.moveBudget,3)}} s。下列单项建议按其余部件沿用现有参数分别反算。</small>
          <article v-for="row in preview.deadline.axes" :key="row.axis" class="gs-stack ms-deadline-axis">
            <h5>{{row.axis}} 轴 · {{row.critical?'限制 '+row.critical+' 个动作':'需同步提速'}}</h5>
            <p>{{row.step}} · 本轴 {{fmt(row.duration,3)}} s，分配 {{fmt(row.budget,3)}} s。试算所需峰值速度 {{fmt(row.speed,3)}} mm/s，加减速 {{fmt(row.accel,3)}} / {{fmt(row.decel,3)}} m/s²。</p>
            <ul class="ms-optimization-warning"><li v-for="limit in row.limits" :key="limit">{{limit}}</li></ul>
            <dl>
              <div v-for="suggestion in row.suggestions" :key="suggestion.label">
                <dt>{{suggestion.label}}　<b>{{suggestion.value}}</b></dt>
                <dd>{{suggestion.detail}}</dd>
              </div>
            </dl>
          </article>
        </template>
      </section>
    </div>
  </section>
</template>

<style scoped>
.ms-optimization,.ms-optimization-details{gap:8px}
.ms-optimization .gs-line{justify-content:space-between}
.ms-optimization p,.ms-optimization ul{margin:0}
.ms-optimization small{color:var(--pdm-text-soft)}
.ms-optimization-warning{color:var(--pdm-orange)}
.ms-optimization .gs-scroll{overflow-x:auto}
.ms-optimization table{width:100%;table-layout:fixed;min-width:244px}
.ms-optimization thead th:first-child{width:12%}
.ms-optimization td span,.ms-optimization td b{display:inline-block;white-space:nowrap}
.ms-optimization td,.ms-optimization th{text-align:center;padding:6px}
.ms-deadline,.ms-deadline-axis{gap:6px}
.ms-combination{padding-block:8px;border-block:1px solid var(--pdm-container-border,var(--pdm-border))}
.ms-combination-review{gap:6px}
.ms-optimization .ms-review-table{min-width:430px}
.ms-optimization .ms-review-table th:first-child{width:25%}
.ms-optimization .ms-review-table td{text-align:left;overflow-wrap:anywhere}
.ms-deadline-axis{padding-block:8px;border-top:1px solid var(--pdm-container-border,var(--pdm-border))}
.ms-deadline h4,.ms-deadline h5,.ms-deadline dl,.ms-deadline dd{margin:0}
.ms-deadline h4,.ms-deadline h5{font-size:var(--pdm-font-size-heading)}
.ms-deadline dl{display:grid;gap:5px}
.ms-deadline dd{font-size:var(--pdm-font-size-caption);color:var(--pdm-text-soft)}
</style>
