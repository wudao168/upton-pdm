<script setup lang="ts">
import { computed } from 'vue'
import { pressFitReportName } from '../designTools/calculatorPdfTitle'
import { assumptions, describeMode, fmt, recommendFriction, short, type PressFit, type PressResult } from '../designTools/pressFit'
import CalculatorPrintFrame from './CalculatorPrintFrame.vue'
import PressFitPlot from './PressFitPlot.vue'

const reportTitle = pressFitReportName + '报告'
const props = defineProps<{
  study: PressFit; result: PressResult; printing?: boolean; documentNumber?: string
  comparison?: { name: string; result: PressResult }
}>()
const info = computed(() => {
  const s = props.study, g = props.result.g, offsets = g.offsets
  const strength = (value: string) => value.trim() ? value + ' MPa' : '未填写'
  return [
    ['项目编号',s.project],['项目名称',s.projectName],['客户',s.customer],['产品名称',s.product],
    ['方案',s.item],['日期',s.date],['编制人',s.tester],['配合方式',describeMode(s)],
    ['配合直径',short(g.d)+' mm'],['轴内径',s.inner+' mm'],['套外径',s.hub+' mm'],['压合长度',s.length+' mm'],
    ...(s.mode==='iso'||s.mode==='limits' ? [
      ['轴偏差',short(offsets.shaftLow)+' ～ '+short(offsets.shaftHigh)+' μm'],
      ['孔偏差',short(offsets.holeLow)+' ～ '+short(offsets.holeHigh)+' μm'],
    ] : s.mode==='diameters' ? [['轴外径',s.outer+' mm'],['套内径',s.bore+' mm']] : []),
    ['过盈量',short(g.delta)+' ± '+short((g.max-g.min)/2)+' μm'],['润滑',s.lube],
    ['动摩擦系数',s.friction+' ± '+s.frictionSpread],['设备参考力',s.limit ? s.limit+' kN' : '未设置'],
    ...(s.shaftGrade || s.hubGrade || s.shaftTemper || s.hubTemper ? [
      ['轴牌号',s.shaftGrade],['轴热处理状态',s.shaftTemper],['套牌号',s.hubGrade],['套热处理状态',s.hubTemper],
    ] : []),
    ['轴材料',s.shaftMaterial],['轴弹性模量',s.shaftE+' GPa'],['轴泊松比',s.shaftNu],['轴屈服强度',strength(s.shaftYield)],
    ['套材料',s.hubMaterial],['套弹性模量',s.hubE+' GPa'],['套泊松比',s.hubNu],['套屈服强度',strength(s.hubYield)],
  ]
})
</script>

<template>
  <CalculatorPrintFrame :printing="!!printing" :company="study.company" :title="reportTitle"
    :meta="[study.project, study.product, study.item]" :document-number="documentNumber">
    <article class="ct-paper">
      <section v-if="documentNumber" class="gs-panel">
        <div class="gs-line"><h3>{{printing?'项目及方案信息':reportTitle}}</h3><small v-if="!printing">{{documentNumber}}</small></div>
        <div class="gs-info"><div v-for="[key,value] in info" :key="key">{{key}}　<b>{{value || '—'}}</b></div></div>
      </section>
      <div v-if="documentNumber" class="gs-layout gs-results">
        <PressFitPlot :result="result" :ratio="1" :printing="printing" section/>
        <PressFitPlot :result="result" :ratio="1" :printing="printing"/>
      </div>
      <section class="gs-panel">
        <h3>公差分析 · 有效压合全长</h3>
        <table aria-label="压装工况对比">
          <thead><tr><th>工况</th><th>直径过盈 μm</th><th>动摩擦系数</th><th>接触压力 MPa</th><th>压入力 kN</th><th>轴等效应力 MPa</th><th>套等效应力 MPa</th></tr></thead>
          <tbody>
            <tr v-for="row in result.cases" :key="row.label">
              <th>{{row.label}}</th><td>{{short(row.delta)}}</td><td>{{short(row.mu)}}</td>
              <td>{{fmt(row.pressure)}}</td><td><b>{{fmt(row.force)}}</b></td><td>{{fmt(row.shaftStress)}}</td><td>{{fmt(row.hubStress)}}</td>
            </tr>
          </tbody>
        </table>
        <p v-if="result.impact">单独改变过盈量，压入力浮动 ±{{fmt(result.impact.interference)}} kN。单独改变动摩擦系数，压入力浮动 ±{{fmt(result.impact.friction)}} kN。</p>
        <p v-if="comparison">对比方案「{{comparison.name}}」典型压入力 {{fmt(comparison.result.typical.force)}} kN，当前方案相差 {{fmt(result.typical.force-comparison.result.typical.force)}} kN。</p>
      </section>
      <section v-if="documentNumber" class="gs-panel gs-conclusion">
        <h3>计算依据与风险提示</h3>
        <p>厚壁圆筒模型 v1 · 压入力 F = μπdLp，按最小及最大过盈与摩擦系数组合估算，典型值取区间中点。{{result.check}}。</p>
        <p v-if="study.frictionMode==='auto'">动摩擦系数取区间中点及半宽，依据为{{recommendFriction(study)?.source || '原方案记录'}}。未区分热处理，请按试装校准。</p>
        <p v-else-if="study.frictionMode==='manual'">动摩擦系数或浮动由用户手动填写，按录入值计算。</p>
        <p v-if="study.shaftYieldBasis || study.hubYieldBasis">屈服强度参考牌号　轴 {{study.shaftYieldBasis || (study.shaftYield?'手动输入':'未填写')}}　套 {{study.hubYieldBasis || (study.hubYield?'手动输入':'未填写')}}。请按实际材料及热处理状态复核。</p>
        <p v-for="warning in result.warnings" :key="warning" class="is-danger">{{warning}}</p>
        <p>{{assumptions}}</p>
      </section>
    </article>
  </CalculatorPrintFrame>
</template>
