<script setup lang="ts">
import { computed, nextTick, ref, shallowRef, watch } from 'vue'
import { readSupplyTrace, type SupplyBatchTrace, type SupplyEvent, type SupplyTraceTarget } from '../productionSupply'
import { supplyBatchTrace } from '../supplyBatchTrace'
import { u9UnitName } from '../u9Units'
import { productionMovementLabels } from '../productionTracking'
import ProductionSupplyEntry from './ProductionSupplyEntry.vue'
import ProductionSupplyTraceEvents from './ProductionSupplyTraceEvents.vue'
import '../styles/production-supply-trace.css'

const props = defineProps<{ token: string; active: boolean; target: SupplyTraceTarget; readOnly?: boolean; roundId?: string; eventId?: string }>()
const emit = defineEmits<{ back: []; follow: [project: string, target: SupplyTraceTarget] }>()
const batch = shallowRef<SupplyBatchTrace>()
const loading = ref(false), error = ref(''), retry = ref(0)
const root = ref<HTMLElement>()
const trace = computed(() => batch.value && supplyBatchTrace(batch.value))
const unit = computed(() => u9UnitName(batch.value?.unit ?? ''))
const total = computed(() => batch.value ? [
  ['原批分配', batch.value.quantity], ['首交', batch.value.delivered], ['首收', batch.value.received],
  ['普通合格', batch.value.qualified], ['让步接收', batch.value.conceded],
  ['累计验收', batch.value.qualified + batch.value.conceded],
] as const : [])
const queues = [
  ['待首交', 'Assigned'], ['待首收', 'ExternalDelivered'], ['待首检', 'QualityReceived'],
  ['待重交', 'Rework'], ['待重收', 'ReworkDelivered'], ['待复检', 'ReworkReceived'],
] as const
const pool = (kind: string) => batch.value?.pools.find(item => item.kind === kind)

watch(() => [props.token, props.active, props.target.releaseId, props.target.lotId, retry.value] as const,
  async ([token, active, releaseId, lotId], _, cleanup) => {
    batch.value = undefined
    error.value = ''
    loading.value = false
    if (!token || !active) return
    const request = new AbortController()
    cleanup(() => request.abort())
    loading.value = true
    try {
      const result = await readSupplyTrace(token, { releaseId, lotId }, request.signal)
      if (request.signal.aborted) return
      batch.value = result
      await nextTick()
      if (props.roundId) jump(props.roundId)
      if (props.eventId) {
        const parent = Array.from(root.value?.querySelectorAll<HTMLElement>('[data-round]') ?? [])
          .find(section => section.dataset.round === props.roundId) ?? root.value
        const match = Array.from(parent?.querySelectorAll<HTMLElement>('[data-supply-event]') ?? [])
          .find(element => element.dataset.supplyEvent === props.eventId)
        if (match) {
          match.classList.add('supply-trace__selected-event')
          match.scrollIntoView({ block: 'nearest' })
        }
      }
    } catch {
      if (!request.signal.aborted) error.value = '无法读取该批次，请核对项目的外协追溯权限或刷新重试。'
    } finally {
      if (!request.signal.aborted) loading.value = false
    }
  }, { immediate: true })

function related(event: SupplyEvent, current?: string) {
  if (event.kind !== 'Rework') return
  const id = event.reworkId === current ? event.previousReworkId : event.reworkId
  if (id && id !== current) return trace.value?.rounds.find(round => round.id === id)
}

function jump(id: string) {
  const section = Array.from(root.value?.querySelectorAll<HTMLDetailsElement>('details[data-round]') ?? [])
    .find(item => item.dataset.round === id)
  if (!section) return
  section.open = true
  section.querySelector('summary')?.focus({ preventScroll: true })
  section.scrollIntoView({ block: 'nearest' })
}
</script>

<template>
  <section ref="root" class="supply-trace" aria-label="外协批次追溯详情" :aria-busy="loading">
    <header class="supply-trace__heading">
      <button type="button" class="pdm-secondary-action" @click="emit('back')">返回批次</button>
      <div v-if="batch">
        <h2>{{ batch.drawing }} {{ batch.name }} <span>{{ batch.revision }}</span></h2>
        <p>{{ batch.project }} · {{ batch.projectName }} · {{ batch.package }} · {{ batch.supplier }}</p>
        <p :title="batch.lotId">外协批次 {{ batch.lotId.slice(0, 8) }} · {{ batch.stage }}</p>
      </div>
      <button v-if="batch?.canOpenFollowUp && !readOnly" type="button" class="pdm-secondary-action"
        @click="emit('follow', batch.project, target)">查看跟单</button>
      <button type="button" class="pdm-secondary-action" :disabled="loading" @click="retry++">刷新</button>
    </header>

    <p v-if="loading" role="status">正在读取所选批次的流转记录…</p>
    <p v-else-if="error" role="alert">{{ error }}</p>
    <template v-else-if="batch && trace">
      <dl class="supply-trace__metrics" aria-label="批次数量汇总">
        <div v-for="[label, quantity] in total" :key="label">
          <dt>{{ label }}</dt><dd>{{ quantity }} <small>{{ unit }}</small></dd>
        </div>
      </dl>
      <dl class="supply-trace__queues" aria-label="各环节待办数量">
        <div v-for="[label, kind] in queues" :key="kind">
          <dt>{{ label }}</dt><dd>{{ pool(kind)?.quantity ?? 0 }} {{ unit }}
            <small v-if="pool(kind)?.pausedQuantity">（暂停 {{ pool(kind)?.pausedQuantity }}）</small>
          </dd>
        </div>
      </dl>

      <section aria-labelledby="supply-trace-first">
        <h3 id="supply-trace-first">分批交货与首检</h3>
        <ProductionSupplyTraceEvents label="分批交货与首检流水" :events="trace.first" :describe="trace.movement"
          :related="event => related(event)" @jump="jump" />
      </section>

      <section aria-labelledby="supply-trace-rounds">
        <h3 id="supply-trace-rounds">返工与退货补交 <small>{{ trace.rounds.length }} 轮</small></h3>
        <p v-if="!trace.rounds.length" class="pdm-empty-info">暂无可归属到轮次的返工记录</p>
        <details v-for="(round, index) in trace.rounds" :key="round.id" :data-round="round.id"
          class="supply-trace__round" :open="index >= trace.rounds.length - 2">
          <summary>
            <strong>{{ round.title }}</strong>
            <span>退回 {{ round.returned }} {{ unit }}</span>
            <span>重交 {{ round.delivered }} · 重收 {{ round.received }} · 复检合格 {{ round.passed }}</span>
            <span v-if="round.conceded">让步 {{ round.conceded }}</span>
            <span v-if="round.promise || round.contacts">本轮交期 {{ round.promise || '待确认' }} · 催办 {{ round.contacts }} 次</span>
          </summary>
          <p v-if="round.remaining" class="supply-trace__remaining">本轮待重交 {{ round.remaining[0] }} · 待重收 {{ round.remaining[1] }} · 待复检 {{ round.remaining[2] }} {{ unit }}</p>
          <p v-else class="supply-trace__remaining">本轮余量待核对，请同时查看批次汇总和来源未明确的记录。</p>
          <ProductionSupplyTraceEvents :label="round.title + '流转流水'" :events="round.events"
            :describe="event => trace!.movement(event, round)" :related="event => related(event, round.id)" @jump="jump" />
          <div v-if="round.entries.length" class="supply-trace__follow-up">
            <h4>{{ round.title }}交期与催办</h4>
            <ProductionSupplyEntry v-for="entry in round.entries" :key="entry.requestId" :entry="entry"
              :label="entry.kind === 'ReworkPromise' ? '返工交期' : '返工催办'" />
          </div>
        </details>
      </section>

      <section v-if="trace.unknown" aria-labelledby="supply-trace-unknown">
        <h3 id="supply-trace-unknown">来源未明确</h3>
        <p>原始数量已保留。当前流水无法唯一识别收货、检验或跟单记录所属的轮次。</p>
        <ProductionSupplyTraceEvents label="来源未明确的流水" :events="trace.unknownEvents" :describe="trace.movement"
          :related="event => related(event)" @jump="jump" />
        <ProductionSupplyEntry v-for="entry in trace.unknown.entries" :key="entry.requestId" :entry="entry"
          :label="entry.kind === 'ReworkPromise' ? '返工交期' : '返工催办'" />
      </section>

      <details v-if="trace.other.length">
        <summary>其他批次流水（{{ trace.other.length }} 条）</summary>
        <ProductionSupplyTraceEvents label="其他批次流水" :events="trace.other" :describe="trace.movement" />
      </details>
      <details v-if="batch.previousEvents?.length">
        <summary>此前分配的历史流水（{{ batch.previousEvents.length }} 条）</summary>
        <ProductionSupplyTraceEvents label="此前分配的历史流水" :events="batch.previousEvents"
          :describe="event => productionMovementLabels[event.disposition || event.kind] || '流程变更'" />
      </details>
    </template>
  </section>
</template>
