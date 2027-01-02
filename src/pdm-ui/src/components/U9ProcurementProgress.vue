<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { U9ProcurementSyncRun } from '../types'

const props = defineProps<{ run?: U9ProcurementSyncRun | null; delayed: boolean; active: boolean; automatic?: boolean }>()
const live = computed(() => props.run?.status === 'Running')
const unsuccessful = computed(() => props.run?.status === 'Failed' || props.run?.status === 'Interrupted')
const progress = computed(() => props.run?.progress)
const tick = ref(0)
const slowPageMs = 60_000

// 仅在两次成功采样之间补计时间，业务进度始终取自服务端。
watch([() => props.run, () => props.active, () => props.delayed], (_, __, cleanup) => {
  tick.value = 0
  if (!live.value || !props.active || props.delayed) return
  const start = performance.now()
  const timer = window.setInterval(() => { tick.value = performance.now() - start }, 1000)
  cleanup(() => window.clearInterval(timer))
}, { immediate: true })

function duration(ms: number) {
  const total = Math.floor(Math.max(ms, 0) / 1000)
  if (ms > 0 && total < 1) return '不足 1 秒'
  return (total >= 60 ? Math.floor(total / 60) + ' 分 ' : '') + total % 60 + ' 秒'
}
const fallback = computed(() => props.run ? Math.max(0, Date.now() - Date.parse(props.run.startedAt)) || 0 : 0)
// 与公共实体读取顺序一致。核对明细会穿插执行多次，不能按首次上报的次序判断其他单据是否完成。
const documents = ['领料申请', '请购', '标准采购', '采购入库', '材料出库', '杂发出库', '转换入库', '采购交期']
const stages = computed(() => {
  const data = progress.value
  const reported = new Map(data?.stages.map(stage => [stage.name, stage]))
  const gaps = new Set(data?.pageGaps?.map(gap => gap.stage))
  return documents.map(name => {
    const stats = reported.get(name)
    const current = live.value && data?.stage === name
    const gap = gaps.has(name)
    const stopped = !live.value && props.run?.status !== 'Succeeded' && data?.stage === name && !data.deferredBatches
    function status() {
      if (current) return '同步中'
      if (gap) return '待补读'
      if (stopped) return props.run?.status === 'Interrupted' ? '已中断' : '失败'
      if (stats) return props.run?.status === 'Succeeded' ? '已完成' : '已读取'
      if (!props.run) return props.delayed ? '状态待刷新' : '未开始'
      if (reported.has('综合查询')) return '合并查询'
      if (!data) return live.value ? '等待进度' : '无记录'
      if (props.run.status === 'Succeeded') return name === '采购交期' && reported.has('标准采购') ? '无需查询' : '无记录'
      return live.value ? '待同步' : '未执行'
    }
    return { name, stats, current, gap, stopped, status: status() }
  })
})
const otherStages = computed(() => progress.value?.stages.filter(stage => !documents.includes(stage.name)))
const snapshotSubmitted = computed(() => props.run?.status === 'Succeeded' &&
  !otherStages.value?.some(stage => stage.name === '提交快照'))
const slow = computed(() => live.value && progress.value?.pending.length &&
  progress.value.idleMs + tick.value >= slowPageMs)
const longest = computed(() => progress.value?.stages.reduce((a, b) => a.elapsedMs >= b.elapsedMs ? a : b,
  { name: '', elapsedMs: 0 }))
</script>

<template>
  <section class="procurement-progress" aria-label="项目采购同步进度">
    <div class="progress-head">
      <strong role="status" :class="{ attention: unsuccessful }">{{ !run ? '同步内容' : live ? (progress?.stage ?? '等待服务返回进度') : run.status === 'Succeeded' ? '本轮已完成'
        : unsuccessful ? '本轮快照未更新' : '状态待刷新' }}</strong>
      <span v-if="unsuccessful && progress?.stage">最后记录 · {{ progress.stage }}</span>
      <span v-if="progress?.deferredBatches && run?.status !== 'Succeeded'" class="attention">
        {{ live ? '待补读' : '等待补读' }} {{ progress.deferredBatches.toLocaleString('zh-CN') }} 批<template v-if="unsuccessful && automatic === false">，自动同步已关闭</template>
      </span>
      <span v-if="progress?.mode">{{ progress.resuming ? '断点续传 · ' : '' }}{{ progress.mode }}</span>
      <span v-if="live">已运行 {{ duration((progress?.elapsedMs ?? fallback) + tick) }}</span>
      <span v-else-if="longest?.name">耗时最长 · {{ longest.name }} {{ duration(longest.elapsedMs) }}</span>
      <span v-if="progress?.projectCount != null">项目编号 {{ progress.projectCount.toLocaleString('zh-CN') }} 个</span>
      <span v-if="progress && progress.pages">已校验 {{ progress.pages }} 页 · 原始记录 {{ progress.rows.toLocaleString('zh-CN') }} 行</span>
      <span v-if="progress?.reusedRows">已复用 {{ progress.reusedRows.toLocaleString('zh-CN') }} 行</span>
      <span v-if="progress?.resuming || progress?.checkpointPages">从断点直接恢复 {{ (progress.checkpointPages ?? 0).toLocaleString('zh-CN') }} 页</span>
      <span v-if="progress?.splitPages">异常页 {{ progress.splitPages }} 页 · 已拆分恢复 {{ progress.recoveredPages ?? 0 }} 页</span>
      <span v-if="progress?.splitRequests">拆分及核对 {{ progress.splitRequests }} 次</span>
      <span v-if="progress?.reusedSplitRows">复用页内明细 {{ progress.reusedSplitRows.toLocaleString('zh-CN') }} 行</span>
      <span v-if="progress?.skippedRows" class="attention">跳过 {{ progress.skippedRows.toLocaleString('zh-CN') }} 行待补读</span>
      <span v-if="progress?.reviewCompleted">含已完成单据复核</span>
      <span v-if="progress?.requestCount != null">实际查询 {{ progress.requestCount.toLocaleString('zh-CN') }} 次</span>
      <span v-if="progress?.loadedRows">已读明细 {{ progress.loadedRows.toLocaleString('zh-CN') }} 行</span>
      <span v-if="progress?.fallbackPages">整页重读 {{ progress.fallbackPages }} 页</span>
      <span v-if="progress?.retries">重试 {{ progress.retries }} 次</span>
      <span v-if="progress?.renewals">重新认证 {{ progress.renewals }} 次</span>
    </div>
    <div v-if="progress?.completedRows" class="progress-head" aria-label="已完成单据复用统计">
      <strong>已完成单据复用</strong>
      <span>请购 {{ progress.completedRows.requisitions.toLocaleString('zh-CN') }} 行</span>
      <span>采购 {{ progress.completedRows.orders.toLocaleString('zh-CN') }} 行</span>
      <span>入库 {{ progress.completedRows.receipts.toLocaleString('zh-CN') }} 行</span>
      <span>出库 {{ progress.completedRows.issues.toLocaleString('zh-CN') }} 行</span>
      <span>跳过交期 {{ progress.completedRows.omittedShipmentLines.toLocaleString('zh-CN') }} 行，少查 {{ progress.completedRows.savedBatches }} 批</span>
    </div>
    <details v-if="progress?.pageGaps?.length" class="page-gaps">
      <summary>查看待补读明细（{{ progress.pageGaps.length }} 页{{ progress.pageGaps.length >= 20 ? '，最多显示前 20 页' : '' }}） · 补齐前保留原快照</summary>
      <p v-for="(gap, index) in progress.pageGaps" :key="index">
        <b>{{ gap.stage }} · {{ gap.scope }}第 {{ gap.batch }} 批 · 第 {{ gap.page }} 页</b>
        <span v-if="gap.pendingRows != null"> · 待补读 {{ gap.pendingRows }} 行</span>
        <span v-if="gap.skippedPositions.length"> · 页内第 {{ gap.skippedPositions.join('、') }} 行</span>
        <span> · {{ gap.reason }}</span>
      </p>
    </details>
    <p v-if="!live && progress?.failedPage && !progress.pageGaps?.length" class="attention">
      首次异常位置 · {{ progress.failedPage.scope }} · 第 {{ progress.failedPage.batch }} / {{ progress.failedPage.batches }} 批 · 第 {{ progress.failedPage.page }} 页 · {{ progress.failedPage.action }}
    </p>
    <div v-if="live && progress?.pending.length" class="page-reads">
      <span v-for="page in progress.pending" :key="page.scope">
        {{ page.scope }} · 第 {{ page.page }} 页<template v-if="page.batches"> · 第 {{ page.batch }} / {{ page.batches }} 批</template><template v-if="page.action"> · {{ page.action }}</template> · 已用 {{ duration(page.elapsedMs + tick) }}
      </span>
    </div>
    <p v-if="delayed" class="attention">暂时无法刷新状态，当前显示上次读取结果。请检查网络或点击「刷新状态」。</p>
    <p v-else-if="slow && progress" class="attention">已连续 {{ duration(progress.idleMs + tick) }} 未读到下一页，正在等待 U9C 返回。整轮成功后才更新快照。</p>
    <p v-else-if="live && !progress">暂未取得本轮分阶段数据，页面会自动刷新。请勿重复启动同步。</p>
    <div class="stage-list" aria-label="各阶段用时">
      <div v-for="stage in stages" :key="stage.name" :class="{ current: stage.current, waiting: !stage.stats && !stage.current }">
        <div class="stage-heading">
          <span>{{ stage.name }}</span>
          <small :class="{ attention: stage.stopped || stage.gap }">{{ stage.status }}</small>
        </div>
        <b>{{ stage.stats ? duration(stage.stats.elapsedMs + (stage.current ? tick : 0)) : '—' }}</b>
        <small>
          <template v-if="stage.stats?.pages != null">{{ stage.stats.pages }} 页 · {{ stage.stats.rows.toLocaleString('zh-CN') }} 行</template>
          <span v-if="stage.current && stage.gap" class="attention"> 待补读</span>
        </small>
      </div>
    </div>
    <p v-if="otherStages?.length || snapshotSubmitted" class="processing">
      <span v-for="stage in otherStages" :key="stage.name" :class="{ current: live && stage.name === progress?.stage }">
        {{ stage.name }} {{ duration(stage.elapsedMs + (live && stage.name === progress?.stage ? tick : 0)) }}
        <template v-if="stage.pages"> · {{ stage.pages }} 页 · {{ stage.rows.toLocaleString('zh-CN') }} 行</template>
      </span>
      <span v-if="snapshotSubmitted">快照已提交</span>
    </p>
    <p v-if="progress?.fullCheckHours">每 {{ progress.fullCheckHours }} 小时全量复核一次。同轮断点直接续传，旧轮次的页核对后复用。失败页补齐后更新快照。</p>
    <p v-if="progress && progress.pages">原始记录包含版本核对、多路匹配和关联补查，去重后才计入快照。各阶段用时包含该阶段的并行查询。</p>
  </section>
</template>

<style scoped>
.procurement-progress {
  container-type: inline-size;
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 10px;
  font-size: var(--pdm-font-size-body);
  font-variant-numeric: tabular-nums;
  padding: 14px 0;
  border-block: 1px solid var(--pdm-border-soft);
}
.progress-head, .page-reads, .processing { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 18px }
.progress-head strong:not(.attention), .current { color: var(--el-color-primary) }
.stage-list small { font-size:var(--pdm-font-size-caption); color:var(--pdm-muted) }
.stage-list { display: grid; grid-template-columns: repeat(8, minmax(0, 1fr)); gap: 8px }
.stage-list > div { display: grid; align-content: start; gap: 4px; background: var(--pdm-nav-bg, var(--pdm-table-header)); border-radius: 8px; padding: 8px 10px }
.stage-list > div > small { min-height: 1.5em }
.stage-heading { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 4px }
.stage-list .current .stage-heading small { color: inherit; font-weight: 600 }
.stage-list .waiting { color: var(--pdm-muted) }
.stage-list .attention { color: var(--pdm-orange); font-size: var(--pdm-font-size-caption) }
.stage-list > .current { background: var(--el-color-primary-light-9); box-shadow: inset 0 0 0 1px var(--el-color-primary) }
@container (max-width: 1239px) { .stage-list { grid-template-columns: repeat(4, minmax(0, 1fr)) } }
@container (max-width: 615px) { .stage-list { grid-template-columns: repeat(2, minmax(0, 1fr)) } }
@container (max-width: 295px) { .stage-list { grid-template-columns: 1fr } }
p { margin: 0; color: var(--pdm-muted); font-size: var(--pdm-font-size-caption); line-height: 1.5 }
.attention { color: var(--pdm-orange); font-size: var(--pdm-font-size-body) }
.page-gaps summary { cursor: pointer; color: var(--pdm-orange) }
.page-gaps p { margin-top: 6px; overflow-wrap: anywhere; font-size: var(--pdm-font-size-body) }
</style>
