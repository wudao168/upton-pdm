<script setup lang="ts">
import { computed } from 'vue'
import { atStroke, fmt, short, type PressResult } from '../designTools/pressFit'

const props = defineProps<{ result: PressResult; ratio: number; section?: boolean; printing?: boolean }>()
const g = computed(() => props.result.g)
const maxY = computed(() => {
  const high = Math.max(props.result.high.force, props.result.limit || 0, .001)
  const power = 10 ** Math.floor(Math.log10(high/4))
  return 4 * power * ([1,1.25,1.5,2,2.5,3,4,5,6,8,10].find(n => n*power*4 >= high) || 10)
})
const y = (force: number) => 189 - 158 * force/maxY.value
const x = computed(() => 55 + props.ratio * 463)
const now = computed(() => atStroke(props.result.typical,props.ratio))
const r = computed(() => Math.max(10,Math.min(51,56*g.value.d/g.value.D)))
const front = computed(() => 263 + 177*props.ratio)
const contact = computed(() => g.value.delta > 0 ? g.value.length*props.ratio : 0)
const accent = computed(() => props.printing ? '#00896b' : 'var(--pdm-theme-accent)')
const amber = computed(() => props.printing ? '#a75600' : 'var(--pdm-orange)')
const blue = computed(() => props.printing ? '#345fa9' : 'var(--pdm-text)')
</script>

<template>
  <section v-if="section" class="gs-panel pf-drawing">
    <div class="gs-line"><h3>二维剖面</h3><span :style="{color:amber}">━ 接触段</span><small>示意 · 非等比例</small></div>
    <svg viewBox="0 0 540 225" width="100%" role="img" aria-label="轴向装配剖面">
      <defs>
        <pattern id="ctPressHatch" width="10" height="10" patternUnits="userSpaceOnUse">
          <path d="M0 10L10 0" stroke="#6388a4" stroke-width="1" opacity=".68"/>
        </pattern>
      </defs>
      <g v-for="(top,i) in [53,109+r]" :key="i">
        <rect x="263" :y="top" width="177" :height="56-r" fill="#719fbe" opacity=".24"/>
        <rect x="263" :y="top" width="177" :height="56-r" fill="url(#ctPressHatch)" stroke="#6388a4"/>
      </g>
      <rect :x="front-211" :y="109-r" width="211" :height="2*r" :fill="accent" fill-opacity=".21" :stroke="accent"/>
      <rect v-if="g.inner>0" :x="front-211" :y="109-r*g.inner/g.d" width="211" :height="2*r*g.inner/g.d" fill="var(--pdm-surface)" :stroke="accent"/>
      <path d="M12 109H520" stroke="currentColor" opacity=".45" stroke-dasharray="12 4 3 4"/>
      <path :d="'M'+(front-253)+' 109h34m-8 -6l8 6 -8 6'" fill="none" :stroke="accent" stroke-width="3"/>
      <g v-if="contact>0">
        <line v-for="sign in [-1,1]" :key="sign" x1="263" :x2="front" :y1="109+sign*r" :y2="109+sign*r" :stroke="amber" stroke-width="4"/>
      </g>
      <path :d="'M263 170v17m0 -5H'+front+'m0 -12v17'" :stroke="amber" fill="none"/>
      <path :d="'M351 48V27M'+Math.min(196,front-104)+' 27L'+Math.min(246,front-104)+' '+(104-r)" stroke="currentColor" opacity=".6"/>
      <g fill="currentColor" font-size="14" text-anchor="middle">
        <text :x="Math.min(196,front-104)" y="20">轴 Ø{{short(g.d+(g.offsets.shaftHigh+g.offsets.shaftLow)/2000)}}</text>
        <text x="351" y="20">套 Ø{{short(g.D)}}</text>
        <text :x="(263+front)/2" y="209" :fill="amber">接触 {{fmt(contact)}} mm</text>
        <text x="75" y="209">压入方向 →</text>
      </g>
    </svg>
  </section>
  <section v-else class="gs-panel pf-curve">
    <div class="gs-line">
      <h3>压入力–位移曲线</h3>
      <span :style="{color:accent}">━ 典型值</span><span>▧ 估算范围</span>
      <span v-if="result.limit>0" :style="{color:amber}">┄ 设备参考力</span>
    </div>
    <svg v-if="Number.isFinite(now)" viewBox="0 0 540 230" width="100%" role="img" aria-label="压入力与位移关系">
      <g font-size="13" fill="currentColor">
        <text x="55" y="16">压入力 / kN</text><text x="286" y="228" text-anchor="middle">位移 / mm</text>
        <g v-for="i in [0,1,2,3,4]" :key="i">
          <path :d="'M55 '+(189-i*39.5)+'H518M'+(55+i*115.75)+' 31V189'" stroke="currentColor" opacity=".14"/>
          <text x="49" :y="194-i*39.5" text-anchor="end">{{short(maxY*i/4)}}</text>
          <text :x="55+i*115.75" y="207" :text-anchor="i===4?'end':'middle'">{{short(g.length*i/4)}}</text>
        </g>
      </g>
      <path :d="'M55 189L518 '+y(result.high.force)+'V'+y(result.low.force)+'Z'" :fill="accent" opacity=".18"/>
      <line v-for="(v,i) in [result.high.force,result.low.force]" :key="i" x1="55" y1="189" x2="518" :y2="y(v)" :stroke="accent" opacity=".5" stroke-dasharray="3 3"/>
      <line x1="55" y1="189" x2="518" :y2="y(result.typical.force)" :stroke="accent" stroke-width="2.6"/>
      <g v-if="result.limit>0">
        <line x1="55" x2="518" :y1="y(result.limit)" :y2="y(result.limit)" :stroke="amber" stroke-dasharray="6 4" stroke-width="1.5"/>
        <text x="518" y="16" text-anchor="end" font-size="13" :fill="amber">设备 {{short(result.limit)}} kN</text>
      </g>
      <line :x1="x" :x2="x" :y1="y(now)" y2="189" :stroke="blue" stroke-dasharray="3 3"/>
      <circle :cx="x" :cy="y(now)" r="5" stroke="var(--pdm-surface)" stroke-width="2" :fill="blue"/>
      <text :x="x+(ratio>.26?-9:9)" :y="y(now)-(ratio>.26?10:30)" :text-anchor="ratio>.26?'end':'start'" :fill="blue" font-size="14">{{fmt(now)}} kN</text>
    </svg>
    <p v-else class="gs-msg">待填写有效的摩擦系数。</p>
  </section>
</template>

<style scoped>
.gs-panel svg{display:block;min-width:0;flex:1;max-height:clamp(205px,28vh,325px);margin:auto;font-family:var(--pdm-font-ui)}
.gs-line span,.gs-line small{font-size:var(--pdm-font-size-caption)}
.pf-drawing svg{border-radius:12px;background:var(--pdm-surface-muted)}
</style>
