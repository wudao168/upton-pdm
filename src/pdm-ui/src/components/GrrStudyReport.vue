<script setup lang="ts">
import { computed } from 'vue'
import CalculatorPrintFrame from './CalculatorPrintFrame.vue'
import { bases, grrFields, grrMetricLabels, grrOperatorLabel, grrVerdicts, leakFields, methods, specifications, totalGrrLabel, type GrrResult, type GrrStudy } from '../designTools/grrStudy'

const props = defineProps<{ study: GrrStudy; result: GrrResult; documentNumber: string; printing?: boolean; savedAt?: string }>()
const fmt = (value: number | null, digits = 3) => value === null || !Number.isFinite(value) ? '—'
  : value !== 0 && (Math.abs(value) >= 1e6 || Math.abs(value) < 0.001) ? value.toExponential(3) : value.toFixed(digits)
const percent = (value: number | null) => value === null || !Number.isFinite(value) ? '—' : fmt(value, 2) + '%'
const info = computed(() => {
  const s = props.study
  return [
    ['项目编号', s.project], ...grrFields.map(([key, label]) => [label, s[key]]),
    ['测试日期', s.date], ['编制人', s.tester], ['分析方法', methods[s.method]],
    ['试验设计', s.parts.length + ' 件 × ' + s.operators.length + ' 人 × ' + s.trials + ' 次'],
    ['研究变差倍数', s.sigma + 'σ'], ['公差方式', specifications[s.spec]],
    ...(s.spec === 'width' ? [['总公差', s.width]] : []),
    ...(s.spec === 'limits' ? [['规格下限', s.lower], ['规格上限', s.upper]] : []),
    ...(s.spec === 'upper' ? [['规格上限', s.upper]] : []),
  ]
})
const rule = computed(() => {
  const { rule: r, preset } = props.study
  return (preset === 'standard' ? '通用标准' : '自定义') + ' · ' + bases[r.basis]
    + ' · 可接受 ' + (r.passInclusive ? '≤ ' : '< ') + r.pass + '%'
    + ' · 有条件接受上限 ' + (r.warnInclusive ? '≤ ' : '< ') + r.warn + '%'
    + ' · ndc ≥ ' + r.ndc + (r.requireNdc ? '（纳入综合判定）' : '（仅提示）')
})
const chartRows = computed(() => props.result.statistics.filter(row => [totalGrrLabel, '重复性', '再现性', '样件间变差'].includes(row.label)))
const lineColors = ['#00896b', '#4059ad', '#b25902', '#922e59', '#4a6494', '#7a710f', '#008699', '#7a549e', '#8b4934', '#526125']
const linePatterns = ['', '8 3', '3 3', '12 3 2 3', '7 3 2 3']
const interaction = computed(() => {
  const rows = props.result.means
  const all = rows.flat()
  const min = Math.min(...all), max = Math.max(...all)
  return {
    min, max,
    lines: props.study.operators.map((_, person) => ({
      person, label: grrOperatorLabel(props.study, person),
      color: lineColors[person % lineColors.length], dash: linePatterns[person % linePatterns.length],
      points: rows.map((row, i) => {
        const x = 44 + i / (rows.length - 1) * 478
        const y = max === min ? 73 : 132 - (row[person]! - min) / (max - min) * 118
        return [x, y]
      }),
    })),
  }
})
</script>

<template>
  <CalculatorPrintFrame :printing="!!printing" :company="study.company" title="GRR 量具重复性与再现性分析报告"
    :meta="[study.project, study.product, study.item || study.device]" :document-number="documentNumber">
    <article class="ct-paper">
      <section class="gs-panel">
        <h3>项目信息</h3>
        <div class="gs-info"><div v-for="[label, value] in info" :key="label">{{ label }}　<b>{{ value || '—' }}</b></div></div>
        <div v-if="study.template === 'leak'" class="gs-info">
          <div v-for="[key, label] in leakFields" :key="key">
            {{ label }}　<b>{{ study.leak[key] || '—' }}{{ key === 'pressure' ? ' ' + study.leak.pressureUnit : '' }}</b>
          </div>
        </div>
      </section>
      <div class="gs-layout gs-results">
        <div class="gs-stack">
          <section class="gs-panel">
            <h3>变差组成</h3>
            <svg viewBox="0 0 540 122" width="100%" role="img" aria-label="各变差来源的研究变差百分比">
              <g v-for="(row, i) in chartRows" :key="row.label">
                <text x="4" :y="i * 25 + 20" fill="currentColor">{{ row.label }}</text>
                <rect x="100" :y="i * 25 + 11" width="375" height="11" fill="currentColor" opacity=".08"/>
                <rect x="100" :y="i * 25 + 11" :width="3.75 * (row.study ?? 0)" height="11" fill="#00896b"/>
                <text x="481" :y="i * 25 + 20" fill="currentColor">{{ percent(row.study) }}</text>
              </g>
            </svg>
          </section>
          <section class="gs-panel">
            <h3>样件 × 测量员交互图</h3>
            <svg viewBox="0 0 540 155" width="100%" role="img" aria-label="各测量员对每个样件的平均测量读数">
              <path d="M44 12V132H525" fill="none" stroke="currentColor" opacity=".35"/>
              <text x="40" y="16" text-anchor="end" fill="currentColor">{{ fmt(interaction.max) }}</text>
              <text x="40" y="132" text-anchor="end" fill="currentColor">{{ fmt(interaction.min) }}</text>
              <text x="44" y="150" fill="currentColor">{{ study.parts[0]?.label }}</text>
              <text x="522" y="150" text-anchor="end" fill="currentColor">{{ study.parts.at(-1)?.label }}</text>
              <g v-for="line in interaction.lines" :key="line.person">
                <polyline :points="line.points.map(point => point.join(',')).join(' ')" :stroke="line.color"
                  :stroke-dasharray="line.dash" stroke-width="2" fill="none"/>
                <circle v-for="([x,y], i) in line.points" :key="i" :cx="x" :cy="y" r="2.5" :fill="line.color">
                  <title>{{ line.label }} · {{ study.parts[i]?.label }} · {{ fmt(result.means[i]?.[line.person] ?? null) }}</title>
                </circle>
              </g>
            </svg>
            <div class="gs-line"><span v-for="line in interaction.lines" :key="line.person"
              :style="{ color: line.color }">{{ grrOperatorLabel(study, line.person, true) }}</span></div>
          </section>
        </div>
        <div class="gs-stack">
          <div class="gs-metrics">
            <section v-for="(label, metric) in grrMetricLabels" :key="metric" class="pdm-stat-card gs-index">
              <span>{{ label }}</span>
              <div class="gs-grr-value">
                <strong>{{ metric === 'ndc' ? fmt(result.ndc, 0) : percent(result.primary[metric]) }}</strong>
                <small v-if="metric === study.rule.basis" class="gs-grr-basis">主判据</small>
              </div>
            </section>
          </div>
          <section class="gs-panel">
            <h3>统计结果</h3>
            <table>
              <thead><tr><th>变差来源</th><th>标准差</th><th>%方差贡献</th><th>%研究变差</th><th>%公差</th></tr></thead>
              <tbody><tr v-for="row in result.statistics" :key="row.label"><th scope="row">{{ row.label }}</th>
                <td>{{ fmt(row.deviation) }}</td><td>{{ fmt(row.contribution, 2) }}</td><td>{{ fmt(row.study, 2) }}</td><td>{{ fmt(row.tolerance, 2) }}</td>
              </tr></tbody>
            </table>
          </section>
          <section class="gs-panel gs-conclusion">
            <h3>分析结论　<span :class="{ 'gs-grr-warning': result.verdict === 'warn' || result.verdict === 'ndc' }"
              :data-gage-pass="result.verdict === 'pass' ? 'true' : result.verdict === 'fail' ? 'false' : undefined">{{ grrVerdicts[result.verdict] }}</span></h3>
            <p>{{ rule }}</p>
            <p v-if="result.warning">{{ result.warning }}</p>
            <p v-if="result.ndcLow">ndc 低于设定最低值 {{ study.rule.ndc }}。</p>
            <p v-if="result.interactionP !== null">
              交互检验 p 值 {{ fmt(result.interactionP) }}，显著性水平 {{ study.alpha }}。
              {{ result.interactionIncluded ? '保留样件与测量员交互项。' : '交互项并入重复性误差。' }}
            </p>
            <div aria-label="指标说明">
              <p><b>{{ grrMetricLabels.study }}</b>　测量系统变差占本次研究总变差的比例。</p>
              <p><b>{{ grrMetricLabels.tolerance }}</b>　衡量测量变差相对于产品规格的大小。<template v-if="study.spec === 'upper'">以读数均值到规格上限的余量为基准。</template></p>
              <p><b>{{ grrMetricLabels.ndc }}</b>　可区分类别数，表示量具能将本次样件的测量特性可靠地区分成多少组。</p>
            </div>
            <slot name="confirmation"/>
            <p v-if="!$slots.confirmation || savedAt">确认结果　{{ study.decision || '待确认' }}<template v-if="study.note">　{{ study.note }}</template>
              <template v-if="study.decision && savedAt">　确认人　{{ study.tester }}　{{ savedAt.slice(0, 10) }}</template>
            </p>
          </section>
        </div>
      </div>
      <section v-if="printing || !$slots.confirmation" class="gs-original">
        <h3>原始测量数据 · {{ study.unit || '读数' }}</h3>
        <section v-for="(_, operator) in study.operators" :key="operator" class="gs-panel">
          <h3>{{ grrOperatorLabel(study, operator, true) }}</h3>
          <table><thead><tr><th>样件编号</th><th v-for="trial in study.trials" :key="trial">第 {{ trial }} 次</th></tr></thead>
            <tbody><tr v-for="part in study.parts" :key="part.label"><th scope="row">{{ part.label }}</th>
              <td v-for="(value, trial) in part.values[operator]" :key="trial">{{ value }}</td>
            </tr></tbody>
          </table>
        </section>
      </section>
    </article>
  </CalculatorPrintFrame>
</template>

<style>
.gs-grr-value > strong {
  font-size: 24px;
  line-height: 1.1;
}
.gs-report:where(.cycle-time-print) .gs-grr-value > strong { font-size: 16pt; }
.gs-grr-basis {
  white-space: nowrap;
  color: var(--pdm-text-soft);
  font-weight: 400;
  margin-inline-start: 4px;
}
</style>
