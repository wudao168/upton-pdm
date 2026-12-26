<script setup lang="ts">
import { computed, ref } from 'vue'
import { Check, X } from '@lucide/vue'
import { canSignNode } from '../approvalParticipants'
import { useUserDisplayName } from '../userDisplay'
import type { ApprovalStep, ElectricalReviewProgress } from '../types'

const props = defineProps<{
  steps: (ApprovalStep | ElectricalReviewProgress)[]
  state: string
  username?: string
  compact?: boolean | 'inline'
  emergency?: boolean
  readOnly?: boolean
  workspace?: boolean
}>()
const display = useUserDisplayName()
const name = (account?: string) => display(account, '姓名待补充')
const accountKey = (account?: string) => account?.trim().toLowerCase() || ''
const mine = (account?: string) => !!accountKey(props.username) && accountKey(account) === accountKey(props.username)
const passed = (step: Pick<ApprovalStep, 'status'>) => step.status === 'approved' || step.status === 'done'
const labels = { approved:'已通过', done:'已通过', current:'审批中', waiting:'待审批', rejected:'已退回', skipped:'未到达', 'auto-skipped':'自动跳过' }
const reviewing = computed(() => ['审批中', '工艺审核', '待批准'].includes(props.state))
const nodes = computed(() => (props.steps ?? []).filter(step => !('id' in step) || step.id !== 'production-release').map((step, index) => {
  if ('names' in step) return {
    step: { id: String(index), stage: step.stage, status:step.status, comment:undefined, detail:'' },
    status:step.status, current:step.status === 'current', approvedByMe:step.signedByMe, myTurn:step.myTurn,
    names:step.names, countersign:step.requireAll, signedCount:step.signedCount, memberCount:step.memberCount,
  }
  const group = step.participants
  const people = group?.members?.length ? group.members : [step.assignee]
  const signatures = new Set(group?.signatures?.map(s => accountKey(s.actor)))
  const pending = people.filter(person => person && (group?.departments?.length ? canSignNode(step, person) : !signatures.has(accountKey(person))))
  const current = reviewing.value && step.status === 'current'
  // Only a recorded signature or decision proves who acted, including substitutions.
  const signed = signatures.has(accountKey(props.username)) || !!group?.departments?.some(d => d.signatures.some(s => mine(s.actor)))
  const approvedByMe = (passed(step) && mine(step.decisionBy)) || (signed && (current || passed(step)))
  const countersign = current && group?.requireAll && people.length > 1
  const reviewers = current ? pending : step.decisionBy ? [step.decisionBy] : people
  const names = reviewers.map(name)
  return {
    step, current, approvedByMe, countersign, myTurn: pending.some(mine), names,
    signedCount: people.filter(p => signatures.has(accountKey(p))).length,
    memberCount: people.length,
    status: step.status === 'current' && !current ? 'waiting' : step.status,
  } as const
}).map(node => ({
  ...node,
  summary: node.names.length > 1 ? node.names[0] + '等' + node.names.length + '人' : node.names[0] || '姓名待补充',
  label: node.status === 'auto-skipped' && node.step.detail ? node.step.detail : labels[node.status],
})))
const current = computed(() => nodes.value.find(n => n.current))
const rejected = computed(() => nodes.value.find(n => n.status === 'rejected'))
const autoSkipped = computed(() => nodes.value.filter(n => n.status === 'auto-skipped').length)
const completed = computed(() => nodes.value.filter(n => passed(n.step)).length + autoSkipped.value)
const own = computed(() => nodes.value.filter(n => n.approvedByMe).at(-1))
const outcome = computed(() => {
  if (props.state === '已退回' || rejected.value) return { tone: 'rejected', text: '已退回修改' }
  if (props.state === '发布失败') return { tone: 'rejected', text: '审批完成 · 发布失败' }
  if (props.state === '发布中') return { tone: 'publishing', text: '审批完成 · 发布中' }
  if (props.state === '已发布') return { tone: 'approved', text: '审批完成 · 已发布' }
  if (current.value) {
    const action = props.emergency ? '紧急代批' : current.value.myTurn ? (props.readOnly ? '当前仅可查看' : '待您审核') : '当前等待' + current.value.summary + '处理'
    return { tone: 'current', text: action }
  }
  if (nodes.value.length && completed.value === nodes.value.length) return { tone: 'approved', text: '审批已完成' }
  return { tone: 'waiting', text: props.state }
})
const emit = defineEmits<{ inspect: [id: string] }>()
const inspectedId = ref('')
const inspected = computed(() => nodes.value.find(node => node.step.id === inspectedId.value))
function inspect(id: string) {
  inspectedId.value = inspectedId.value === id ? '' : id
  if (inspectedId.value) emit('inspect', id)
}
</script>

<template>
  <div v-if="nodes.length && (workspace || state !== '草稿')" class="release-flow" :class="{ 'is-workspace': workspace, 'is-compact': compact, 'is-inline': compact === 'inline' }" role="group" :aria-label="state === '草稿' ? '拟审批流程' : '发布审批进度'">
    <div v-if="!workspace" class="flow-heading">
      <strong v-if="!compact">审批进度</strong>
      <span class="flow-count"><span>已完成 </span>{{ completed }}/{{ nodes.length }}</span>
      <span v-if="!compact && autoSkipped" class="flow-count">含自动跳过 {{ autoSkipped }} 个节点</span>
      <span v-if="!compact && username" class="flow-login">当前登录人：{{ name(username) }}</span>
      <strong v-if="compact && current" class="flow-now" :title="[current.step.stage, current.names.join('、') || current.summary].join(' · ')">{{ current.step.stage }} · {{ current.summary }}</strong>
      <strong v-if="compact && own" class="flow-own">{{ own.step.comment === '提交人自检' ? '本人已自检' : '本人已通过' }}</strong>
    </div>
    <ol class="flow-track" :class="{ 'is-long': !workspace && nodes.length > 5, 'is-medium': nodes.length > 3 }">
      <li v-for="(node, index) in nodes" :key="node.step.id" :class="'step-' + node.status"
        :aria-current="node.current ? 'step' : undefined" :title="[node.step.stage, node.names.join('、'), node.label].join(' · ')">
        <span class="flow-mark" aria-hidden="true">
          <Check v-if="passed(node.step)" :size="13" :stroke-width="3" />
          <template v-else-if="node.status === 'auto-skipped'">↷</template>
          <X v-else-if="node.status === 'rejected'" :size="13" :stroke-width="3" />
          <template v-else>{{ index + 1 }}</template>
        </span>
        <component :is="workspace && state !== '草稿' ? 'button' : 'span'" class="flow-label" :type="workspace && state !== '草稿' ? 'button' : undefined"
          :aria-expanded="workspace && state !== '草稿' ? inspectedId === node.step.id : undefined" @click="workspace && state !== '草稿' && inspect(node.step.id)">
          <strong>{{ node.step.stage }}</strong>
          <span>{{ workspace ? node.names.join('、') || node.summary : node.summary }}</span>
          <small>{{ state === '草稿' ? '拟审批' : workspace ? labels[node.status] : node.label }}</small>
        </component>
      </li>
    </ol>
    <div v-if="workspace && inspected" class="flow-inspection" aria-live="polite">
      <strong>{{ inspected.step.stage }}</strong>
      <span>{{ inspected.names.join('、') }}</span>
      <span>{{ inspected.step.detail || inspected.label }}</span>
      <span v-if="'emergencySubstitute' in inspected.step && inspected.step.emergencySubstitute">紧急代批　{{ inspected.step.emergencyReason }}</span>
      <span v-else-if="inspected.step.comment">{{ inspected.step.comment }}</span>
      <slot name="record" :id="inspected.step.id" />
      <button type="button" class="pdm-text-action" @click="inspectedId = ''">收起</button>
    </div>
    <template v-if="!compact && !workspace">
      <div class="flow-outcome" :class="'tone-' + outcome.tone" role="status" aria-atomic="true">
        <span v-if="own" class="flow-own"><Check :size="14" :stroke-width="3" />您已完成{{ own.step.stage }}</span>
        <strong>{{ outcome.text }}<template v-if="current && (current.myTurn || emergency)"> · {{ current.step.stage }}</template></strong>
        <span v-if="rejected?.step.comment" class="flow-reason">退回原因：{{ rejected.step.comment }}</span>
      </div>
      <details v-if="current && current.memberCount > 1" :key="current.step.id" class="flow-signers">
        <summary>{{ current.countersign ? '会签已通过 ' + current.signedCount + '/' + current.memberCount + ' 人' : '审核人员' }}</summary>
        <span>待审核：{{ current.names.join('、') || '姓名待补充' }}</span>
      </details>
    </template>
  </div>
</template>

<style scoped>
.release-flow {
  --active: #2563d9;
  --ink: color-mix(in srgb, var(--active) 70%, var(--pdm-text));
  --success: color-mix(in srgb, var(--pdm-green) 64%, var(--pdm-text));
  --rail: var(--pdm-container-border, var(--pdm-border));
  color: var(--pdm-text);
  font-size: var(--pdm-font-size-body);
  line-height: 1.45;
  min-width: 0;
  display: grid;
  gap: 8px;
  container-type: inline-size;
  overflow-wrap: anywhere;
}
:global(:root[data-pdm-color-scheme="dark"] .release-flow) { --active: #80b4ff; }
.flow-heading, .flow-own, .flow-outcome { display:flex; align-items:center; flex-wrap:wrap; gap:4px 8px }
.flow-heading strong, .flow-outcome strong { font-size:var(--pdm-font-size-heading); font-weight:650 }
.flow-login { margin-inline-start:auto; color:var(--pdm-muted); font-size:var(--pdm-font-size-caption) }
.flow-count { font-variant-numeric:tabular-nums; color:var(--pdm-muted); font-size:var(--pdm-font-size-caption) }
.flow-track { display:flex; list-style:none; padding:0; margin:0; justify-content:center; min-width:0 }
.flow-track > li { position:relative; display:flex; flex-direction:column; align-items:center; gap:3px; min-width:0; flex:1; max-width:240px }
.flow-track > li:not(:first-child)::before {
  content:''; position:absolute; height:3px; top:9px; right:50%; width:100%; background:var(--rail)
}
.flow-track > li:is(.step-approved,.step-done,.step-auto-skipped,.step-current,.step-rejected)::before { background:var(--pdm-green) }
.flow-mark {
  width:20px; height:20px; flex-shrink:0; display:grid; place-items:center; box-sizing:border-box;
  font-size:var(--pdm-font-size-caption); font-weight:650; border-radius:50%; color:var(--pdm-muted);
  background:var(--pdm-surface); border:1px solid var(--rail); z-index:1
}
.step-approved .flow-mark, .step-done .flow-mark { background:var(--pdm-green); color:var(--pdm-surface); border-color:transparent }
.step-current .flow-mark { background:var(--active); color:var(--pdm-surface); border-color:transparent; box-shadow:0 0 0 3px color-mix(in srgb, var(--active) 20%, var(--pdm-surface)) }
.step-rejected .flow-mark { background:var(--pdm-danger); border-color:transparent; color:var(--pdm-surface) }
.flow-label { display:grid; min-width:0; width:calc(100% - 4px); text-align:center; padding:4px 2px; box-sizing:border-box; border-radius:6px }
.flow-label strong { font-weight:550; font-size:var(--pdm-font-size-heading) }
.flow-label small { font-size:var(--pdm-font-size-caption); color:var(--pdm-muted) }
.step-current .flow-label, .tone-current { background:color-mix(in srgb,var(--active) 10%,var(--pdm-surface)); color:var(--ink) }
.step-current .flow-label strong, .step-current .flow-label small { color:inherit; font-weight:700 }
.step-rejected .flow-label, .step-rejected small, .tone-rejected { background:var(--pdm-danger-soft); color:var(--pdm-danger) }
.step-approved small,.step-done small,.flow-own,.tone-approved { color:var(--success) }
.step-waiting,.step-skipped { color:var(--pdm-muted) }
.step-auto-skipped .flow-mark { font-size:var(--pdm-font-size-heading); color:var(--ink); background:var(--pdm-blue-soft) }
.flow-track.is-long .step-auto-skipped .flow-label { grid-template-columns:1fr 1fr 2fr }
.tone-publishing { color:color-mix(in srgb,var(--pdm-orange) 70%,var(--pdm-text)); background:var(--pdm-orange-soft) }
.tone-approved { background:var(--pdm-green-soft) }
.flow-outcome { padding:7px 9px; border-radius:6px; border-inline-start:3px solid currentColor; justify-content:space-between }
.flow-own { gap:4px; font-weight:650 }
.flow-now { color:var(--ink) }
.flow-reason,.flow-signers span { display:block; width:100%; color:var(--pdm-text) }
.flow-signers summary { cursor:pointer; font-weight:600 }
.flow-track.is-long { flex-direction:column }
.flow-track.is-long > li { flex-direction:row; max-width:none; gap:8px }
.flow-track.is-long > li:not(:first-child)::before { width:3px; height:100%; top:-50%; left:9px }
.flow-track.is-long .flow-label { text-align:left; grid-template-columns:1fr 1fr auto; gap:6px; padding:5px 7px; align-items:center }
@container (max-width: 400px) {
  .flow-track.is-medium { flex-direction:column }
  .flow-track.is-medium > li { flex-direction:row; max-width:none; gap:8px }
  .flow-track.is-medium > li:not(:first-child)::before { width:3px; height:100%; top:-50%; left:9px }
  .flow-track.is-medium .flow-label { text-align:left; grid-template-columns:1fr 1fr auto; gap:6px; padding:5px 7px; align-items:center }
}
.release-flow.is-compact { gap:4px; margin:4px 0 8px }
.is-compact .flow-track { flex-direction:row; gap:3px }
.is-compact .flow-track > li { max-width:none; background:var(--rail); border-radius:3px; height:4px }
.is-compact .flow-track > .step-current { background:var(--active) }
.is-compact .flow-track > :is(.step-approved,.step-done) { background:var(--pdm-green) }
.is-compact .flow-track > .step-auto-skipped { background:var(--pdm-muted) }
.is-compact .flow-track > .step-rejected { background:var(--pdm-danger) }
.is-compact .flow-track > li::before, .is-compact .flow-mark, .is-compact .flow-label { display:none }
.release-flow.is-inline { display:flex; flex:1; align-items:center; gap:8px; margin:0; line-height:1.25 }
.is-inline .flow-track { order:-1; flex:1 0 15%; overflow:hidden }
.is-inline .flow-heading { min-width:0; flex-wrap:nowrap; white-space:nowrap }
.is-inline .flow-now { overflow:hidden; text-overflow:ellipsis }
@container (max-width: 300px) {
  .is-inline .flow-count > span { display:none }
  .is-inline .flow-heading { gap:4px }
}
.is-workspace .flow-track {flex-wrap:wrap;row-gap:6px}
.is-workspace .flow-track>li {flex:1 1 105px;max-width:none}
.is-workspace .flow-track>li::before {width:100%;height:2px;top:9px;left:auto;right:50%}
.is-workspace .flow-track>li:first-child::before {display:none}
.is-workspace .flow-label {display:flex;flex-wrap:wrap;align-items:baseline;justify-content:center;gap:0 6px;border:0;font:inherit;line-height:1.5;cursor:pointer;overflow-wrap:anywhere;padding:2px}
.is-workspace li:not(.step-current,.step-rejected) .flow-label {background:transparent;color:inherit}
.is-workspace .flow-label strong {width:100%;text-align:center}
.is-workspace button.flow-label:is(:hover,[aria-expanded=true]) {background:var(--pdm-blue-soft)}
.is-workspace span.flow-label {cursor:default}
.flow-inspection {display:flex;flex-wrap:wrap;align-items:center;gap:4px 10px;padding:4px 8px;background:var(--pdm-surface-soft);border-radius:8px}
.flow-inspection button {margin-left:auto}
@container (max-width: 400px) {
 .is-workspace .flow-track.is-medium>li {flex:auto}
 .is-workspace .flow-track.is-medium>li:not(:first-child)::before {height:100%;width:2px;left:9px;top:-50%}
 .is-workspace .flow-track.is-medium .flow-label {justify-content:flex-start;gap:5px}
 .is-workspace .flow-track.is-medium .flow-label strong {width:auto}
}
</style>
