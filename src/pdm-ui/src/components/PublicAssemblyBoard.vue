<script setup lang="ts">
import { computed, ref } from 'vue'
import { ArrowRight, ClipboardCheck, Factory, Maximize, Minimize, Pause, Play, UsersRound } from '@lucide/vue'
import { useBoardPresentation } from '../useBoardPresentation'

// 公开屏只展示预先编写的工艺知识，不接入生产记录、账号或工作区。
defineOptions({ inheritAttrs: false })
const props = defineProps<{ active: boolean }>()
const steps = [
  { name: '机械装配', description: '从部件装配到整机集成', team: '机械装配', handover: '装配自检', focus: [132, 202] },
  { name: '电气接线', description: '连接控制系统与执行部件', team: '机械与电气', handover: '接线复核', focus: [392, 151] },
  { name: '整机联调', description: '协调机械动作与电气控制', team: '装配与调试', handover: '动作确认', focus: [245, 118] },
  { name: '功能验证', description: '按照工艺要求逐项验证功能', team: '调试与检验', handover: '验证记录确认', focus: [244, 201] },
  { name: '完工确认', description: '核对装配记录，完成整机交接', team: '装配与检验', handover: '完工复核', focus: [425, 88] },
] as const
const index = ref(0)
const current = computed(() => steps[index.value])
const ordinal = (n: number) => String(n).padStart(2, '0')
const { fullscreen, fullscreenError, playing, reducedMotion, toggleFullscreen, togglePlayback, restart } =
  useBoardPresentation(() => props.active, () => document.documentElement, () => {
    index.value = (index.value + 1) % steps.length
  })

function selectStep(position: number) {
  index.value = position
  restart()
}
</script>

<template>
  <section class="assembly-board" aria-label="生产看板" :class="{ 'is-static': reducedMotion || !active }">
    <div class="assembly-screen">
      <header class="assembly-top">
        <h1><Factory aria-hidden="true" />生产看板</h1>
        <span class="assembly-badge">公开展示 · 工艺演示</span>
        <div class="assembly-actions">
          <button v-if="!reducedMotion" type="button" @click="togglePlayback">
            <component :is="playing ? Pause : Play" aria-hidden="true" />{{ playing ? '暂停轮播' : '继续轮播' }}
          </button>
          <button type="button" @click="toggleFullscreen">
            <component :is="fullscreen ? Minimize : Maximize" aria-hidden="true" />{{ fullscreen ? '退出全屏' : '全屏' }}
          </button>
        </div>
      </header>
      <p v-if="fullscreenError" class="assembly-error" role="status">{{ fullscreenError }}</p>

      <div class="assembly-scene">
        <div class="assembly-legend" :aria-live="playing ? 'off' : 'polite'">
          <span>装配工艺 <b>{{ ordinal(index + 1) }}</b> / {{ ordinal(steps.length) }}</span>
          <h2 :key="current.name">{{ current.name }}</h2>
          <p>{{ current.description }}</p>
        </div>
        <svg class="assembly-drawing" viewBox="0 0 500 350" aria-hidden="true">
          <!-- 通用工装示意。台面、导轨和滑座沿同一轴测方向绘制。 -->
          <g fill="none" stroke="currentColor">
            <ellipse cx="252" cy="227" rx="236" ry="111" stroke-dasharray="2 6" opacity=".45" />
            <ellipse cx="252" cy="227" rx="215" ry="98" opacity=".2" />
          </g>
          <path d="M52 223 212 155 462 231 282 334Z" fill="currentColor" opacity=".12" />
          <g class="assembly-metal" stroke-linejoin="round">
            <g transform="translate(352 98)">
              <path class="light" d="M0 15 34 0 93 26 59 41Z" />
              <path class="shadow" d="M59 41 93 26V132L59 147Z" />
              <g transform="matrix(1 .44 0 1 0 15)">
                <rect width="59" height="106" />
                <rect x="6" y="7" width="47" height="91" class="light" />
                <rect x="12" y="16" width="35" height="22" rx="2" class="dark" />
                <path d="M17 31V24H28V27H36V21H42" stroke="var(--assembly-signal)" fill="none" stroke-width="2" />
                <circle v-for="n in 3" :key="n" :cx="n * 10 + 9" cy="48" r="3" class="teal" />
                <path d="M19 76H40M19 81H40M19 86H40" stroke-width="2" />
              </g>
              <path d="M73 27V-10" stroke-width="4" />
              <rect x="67" y="-26" width="12" height="23" rx="4" class="teal" />
              <path d="M67 -15H79" />
            </g>
            <g transform="matrix(1 .44 0 1 85 181)">
              <rect x="9" y="36" width="15" height="12" class="dark" />
              <rect x="172" y="36" width="15" height="12" class="dark" />
              <rect width="196" height="39" />
              <path d="M0 9H196" />
              <rect v-for="n in 3" :key="n" :x="(n - 1) * 64 + 5" y="14" width="58" height="20" rx="2" class="light" />
            </g>
            <g transform="matrix(1 -.44 0 1 281 267.24)">
              <rect x="92" y="36" width="15" height="12" class="dark" />
              <rect width="118" height="39" class="shadow" />
              <path d="M0 9H118M16 23H102M16 28H102" />
            </g>
            <g transform="matrix(1 .44 -1 .44 203 129.08)">
              <rect width="196" height="118" class="light" />
              <rect x="20" y="21" width="156" height="76" rx="3" class="dark" />
              <rect v-for="n in 13" :key="n" :x="n * 11 + 15" y="26" width="8" height="66" rx="3" />
              <rect x="23" y="18" width="150" height="4" class="teal" />
              <rect x="23" y="96" width="150" height="4" class="teal" />
            </g>
            <path d="M206 198 244 181 282 198V209L244 226 206 209Z" class="teal" />
            <path d="M206 198 244 181 282 198 244 215Z" class="light" />
            <path d="M222 198 244 188 266 198 244 208Z" class="teal" />
            <g v-for="x in [0, 176]" :key="x" :transform="'translate(' + (x + 148) + ' ' + (x * .44 + 34) + ')'">
              <path d="M-8 126 8 119 24 126 8 133Z" class="dark" />
              <path d="M0 6 13 12V127L0 121Z" />
              <path d="M13 12 25 6V121L13 127Z" class="shadow" />
              <path d="M6 17V118" />
            </g>
            <path d="M133 31 153 22 365 115 345 124Z" class="light" />
            <path d="M345 124 365 115V137L345 146Z" class="shadow" />
            <g transform="matrix(1 .44 0 1 133 31)">
              <rect width="212" height="22" />
              <rect x="7" y="6" width="198" height="10" class="dark" />
              <path d="M12 11H200" stroke="var(--assembly-signal)" stroke-width="2" />
            </g>
            <g class="assembly-head" :class="{ 'is-tuning': index === 2 }">
              <path d="M249 111V151" stroke-width="12" />
              <path d="M249 151V162M236 173V160H262V173" fill="none" stroke-width="5" />
              <path d="M224 70 247 60 273 71 250 81Z" class="light" />
              <path d="M224 70 250 81V136L224 125Z" class="teal" />
              <path d="M250 81 273 71V126L250 136Z" class="dark" />
              <path d="M232 85V115M241 89V119" stroke="var(--assembly-signal)" stroke-width="3" />
            </g>
          </g>
          <g class="assembly-pointer" :style="{ transform: 'translate(' + current.focus[0] + 'px,' + current.focus[1] + 'px)' }">
            <circle r="23" fill="currentColor" opacity=".15" />
            <circle r="16" fill="none" stroke="currentColor" stroke-width="2" />
            <circle r="6" fill="currentColor" stroke="var(--pdm-surface)" stroke-width="2" />
          </g>
        </svg>
      </div>

      <ol class="assembly-steps" aria-label="装配工序">
        <li v-for="(step, i) in steps" :key="step.name" :class="{ passed: index > i, selected: i === index }">
          <button type="button" :aria-current="i === index ? 'step' : undefined" @click="selectStep(i)">
            <span>{{ ordinal(i + 1) }}</span>{{ step.name }}
          </button>
        </li>
      </ol>
      <div class="assembly-handover">
        <article><span><UsersRound aria-hidden="true" />工种协同</span><strong>{{ current.team }}</strong></article>
        <article><span><ClipboardCheck aria-hidden="true" />交接要点</span><strong>{{ current.handover }}</strong></article>
        <article><span><ArrowRight aria-hidden="true" />下一环节</span><strong>{{ steps[index + 1]?.name ?? '流程结束' }}</strong></article>
      </div>
    </div>
  </section>
</template>

<style scoped>
.assembly-board {
  --assembly-accent: #006d86;
  --assembly-signal: #72f9ef;
  --assembly-line: color-mix(in srgb, var(--assembly-accent) 22%, var(--pdm-surface));
  --assembly-tint: color-mix(in srgb, var(--assembly-accent) 9%, var(--pdm-surface));
  container: assembly / size;
  width: 100%;
  height: 100%;
  min-height: 0;
  overflow: auto;
  background: color-mix(in srgb, var(--assembly-accent) 5%, var(--pdm-bg));
  color: var(--pdm-text);
  font: var(--pdm-font-size-body) / 1.45 var(--pdm-font-ui);
  font-variant-numeric: tabular-nums;
}
:root[data-pdm-color-scheme="dark"] .assembly-board { --assembly-accent: #73e5f5; }
.assembly-screen {
  --gutter: clamp(14px, 2.3cqmin, 44px);
  --label: clamp(var(--pdm-font-size-heading), 1.18cqw, 36px);
  display: flex;
  flex-direction: column;
  min-height: 100%;
  padding: var(--gutter);
  gap: var(--gutter);
}
.assembly-top, .assembly-top h1, .assembly-actions, .assembly-actions button, .assembly-handover span {
  display: flex;
  align-items: center;
  gap: 8px;
}
.assembly-top { flex-wrap: wrap; gap: 12px; }
.assembly-top h1, .assembly-scene h2, .assembly-board p { margin: 0; }
.assembly-top h1 { font-size: clamp(20px, 1.85cqw, 60px); }
.assembly-top h1 svg { width: 1em; height: 1em; color: var(--assembly-accent); }
.assembly-badge {
  background: var(--assembly-tint);
  color: var(--assembly-accent);
  font-size: clamp(var(--pdm-font-size-body), .95cqw, 26px);
  padding: .3em .85em;
  border-radius: 999px;
}
.assembly-actions { margin-left: auto; }
.assembly-actions button {
  justify-content: center;
  gap: 4px;
  width: 80px;
  height: var(--pdm-button-default);
  border: 1px solid var(--pdm-border);
  border-radius: 999px;
  background: var(--pdm-surface);
  color: var(--pdm-text);
  transition: background-color var(--pdm-transition-fast);
}
.assembly-actions button svg { width: 14px; height: 14px; }
.assembly-actions button:hover { background: var(--assembly-tint); }
.assembly-board button:focus-visible { outline: 2px solid var(--assembly-accent); outline-offset: 2px; }
.assembly-error { color: var(--pdm-danger); }
.assembly-scene, .assembly-handover article {
  border-radius: var(--pdm-stat-card-radius);
  box-shadow: var(--pdm-stat-card-shadow);
  background: var(--pdm-surface);
}
.assembly-scene {
  display: grid;
  position: relative;
  isolation: isolate;
  overflow: hidden;
  grid-template-columns: 44% 56%;
  grid-template-rows: minmax(0, 1fr);
  align-items: center;
  min-height: 225px;
  flex: 1 0 225px;
  padding: 16px 0 16px 6%;
  background: linear-gradient(112deg, var(--pdm-surface) 18%, var(--assembly-tint));
}
.assembly-scene::before {
  content: '';
  position: absolute;
  inset: 0;
  z-index: -1;
  opacity: .09;
  background-image: linear-gradient(var(--assembly-accent) 1px, transparent 1px), linear-gradient(90deg, var(--assembly-accent) 1px, transparent 1px);
  background-size: clamp(18px, 2cqw, 56px) clamp(18px, 2cqw, 56px);
  mask-image: linear-gradient(90deg, transparent 18%, black);
}
.assembly-legend span, .assembly-legend p { font-size: clamp(15px, 1.55cqmin + .6cqw, 46px); color: var(--pdm-text-soft); }
.assembly-legend b { color: var(--assembly-accent); font-size: 1.25em; padding-left: .5em; }
.assembly-legend h2 { margin: .2em 0; font-size: clamp(36px, min(7.0cqw, 13cqh), 220px); line-height: 1.35; letter-spacing: .06em; }
.assembly-drawing { display: block; width: 100%; height: 100%; min-height: 0; color: var(--assembly-accent); }
.assembly-metal { stroke: #264f68; stroke-width: 1.4; fill: #aecddf; }
.assembly-metal .dark { fill: #214b65; }
.assembly-metal .light { fill: #edfaff; }
.assembly-metal .shadow { fill: #749bb3; }
.assembly-metal .teal { fill: #0497ac; }
.assembly-steps {
  display: grid;
  grid-template-columns: repeat(5, minmax(0, 1fr));
  list-style: none;
  margin: 0;
  padding: 0;
}
.assembly-steps li {
  --disc: clamp(26px, 3cqw, 64px);
  position: relative;
  isolation: isolate;
}
.assembly-steps li::before {
  content: '';
  position: absolute;
  inset: calc(var(--disc) / 2 - 1px) 0 auto;
  height: 3px;
  background: var(--assembly-line);
  z-index: -1;
}
.assembly-steps li:first-child::before { left: 50%; }
.assembly-steps li:last-child::before { right: 50%; }
.assembly-steps .passed::before, .assembly-steps .selected:last-child::before { background: var(--assembly-accent); }
.assembly-steps .selected:not(:first-child, :last-child)::before { background: linear-gradient(90deg, var(--assembly-accent) 50%, var(--assembly-line) 50%); }
.assembly-steps button {
  width: 100%;
  padding: 0;
  border: 0;
  background: transparent;
  color: var(--pdm-text-soft);
  font-size: clamp(var(--pdm-font-size-heading), 1.3cqw, 38px);
  display: grid;
  justify-items: center;
  gap: 8px;
}
.assembly-steps span {
  display: grid;
  place-items: center;
  width: var(--disc);
  height: var(--disc);
  border-radius: 50%;
  background: var(--assembly-line);
  font-size: var(--label);
}
.assembly-steps .passed span, .assembly-steps .selected span { background: var(--assembly-accent); color: var(--pdm-surface); }
.assembly-steps .selected button, .assembly-steps button:hover { color: var(--assembly-accent); font-weight: 700; }
.assembly-steps .selected span { box-shadow: 0 0 0 6px var(--assembly-tint); }
.assembly-handover { display: grid; grid-template-columns: repeat(3, 1fr); gap: var(--gutter); }
.assembly-handover article { display: grid; gap: 8px; padding: max(16px, 1.2cqw); }
.assembly-handover span { color: var(--pdm-text-soft); font-size: var(--label); }
.assembly-handover svg { width: 1.6em; height: 1.6em; padding: .27em; border-radius: 50%; background: var(--assembly-tint); color: var(--assembly-accent); }
.assembly-handover strong { font-size: clamp(16px, 1.88cqw, 56px); }
@media (prefers-reduced-motion: no-preference) {
  .assembly-board:not(.is-static) .assembly-pointer { transition: transform 650ms cubic-bezier(.2,.75,.25,1); }
  .assembly-board:not(.is-static) .assembly-head.is-tuning { animation: align-head 2s ease-in-out; }
  .assembly-board:not(.is-static) .assembly-legend h2 { animation: reveal-stage .48s ease-out; }
}
@keyframes align-head { 40%, 60% { transform: translateY(15px); } }
@keyframes reveal-stage { from { transform: translateX(-.12em); opacity: .3; } }
@container assembly (max-width: 620px) {
  .assembly-top { gap: 8px; }
  .assembly-scene { grid-template-columns: 1fr; grid-template-rows: auto minmax(0, 1fr); padding: 18px 8px 4px; text-align: center; min-height: 324px; flex-basis: 324px; }
  .assembly-legend h2 { margin: .08em 0; }
  .assembly-handover { grid-template-columns: 1fr; gap: 8px; }
  .assembly-handover article { display: flex; justify-content: space-between; align-items: center; padding: 12px 16px; }
  .assembly-steps button { font-size: var(--pdm-font-size-body); }
}
@container assembly (max-height: 685px) and (max-width: 620px) {
  .assembly-screen { --gutter: 10px; }
  .assembly-scene { min-height: 250px; flex-basis: 250px; padding-top: 10px; }
  .assembly-handover article { padding: 8px 12px; }
}
@container assembly (max-height: 480px) and (min-width: 621px) {
  .assembly-screen { --gutter: 10px; }
  .assembly-scene { min-height: 145px; flex-basis: 145px; padding-block: 8px; }
  .assembly-handover article { padding: 10px 14px; gap: 4px; }
}
</style>
