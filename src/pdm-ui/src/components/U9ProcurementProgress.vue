<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { U9ProcurementSyncRun } from '../types'

const props = defineProps<{ run: U9ProcurementSyncRun; delayed: boolean; active: boolean }>()
const live = computed(() => props.run.status === 'Running')
const progress = computed(() => props.run.progress)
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
const fallback = computed(() => Math.max(0, Date.now() - Date.parse(props.run.startedAt)) || 0)
const visibleStages = computed(() => progress.value?.stages.filter(stage =>
  stage.pages > 0 || stage.elapsedMs >= 1000 || (live.value && stage.name === progress.value?.stage) ||
  ['确定项目范围', '核对明细', '提交快照'].includes(stage.name)))
const slow = computed(() => live.value && progress.value?.pending.length &&
  progress.value.idleMs + tick.value >= slowPageMs)
const longest = computed(() => progress.value?.stages.reduce((a, b) => a.elapsedMs >= b.elapsedMs ? a : b,
  { name: '', elapsedMs: 0 }))
</script>

<template>
  <section v-if="live || progress || delayed" class="procurement-progress" aria-label="项目采购同步进度">
    <div class="progress-head">
      <strong role="status">{{ live ? (progress?.stage ?? '等待服务返回进度') : run.status === 'Succeeded' ? '本轮已完成'
        : progress?.deferredBatches ? '等待补读' : progress ? '停止于' + progress.stage : '状态待刷新' }}</strong>
      <span v-if="progress?.mode">{{ progress.resuming ? '断点续传 · ' : '' }}{{ progress.mode }}</span>
      <span v-if="live">已运行 {{ duration((progress?.elapsedMs ?? fallback) + tick) }}</span>
      <span v-else-if="longest?.name">耗时最长 · {{ longest.name }} {{ duration(longest.elapsedMs) }}</span>
      <span v-if="progress?.projectCount != null">项目编号 {{ progress.projectCount.toLocaleString('zh-CN') }} 个</span>
      <span v-if="progress && progress.pages">已校验 {{ progress.pages }} 页 · 原始记录 {{ progress.rows.toLocaleString('zh-CN') }} 行</span>
      <span v-if="progress?.reusedRows">已复用 {{ progress.reusedRows.toLocaleString('zh-CN') }} 行</span>
      <span v-if="progress?.resuming || progress?.checkpointPages">从断点直接恢复 {{ (progress.checkpointPages ?? 0).toLocaleString('zh-CN') }} 页</span>
      <span v-if="progress?.deferredBatches">待补读 {{ progress.deferredBatches.toLocaleString('zh-CN') }} 批</span>
      <span v-if="progress?.splitPages">异常页 {{ progress.splitPages }} 页 · 已拆分恢复 {{ progress.recoveredPages ?? 0 }} 页</span>
      <span v-if="progress?.splitRequests">拆分及核对 {{ progress.splitRequests }} 次</span>
      <span v-if="progress?.reusedSplitRows">复用页内明细 {{ progress.reusedSplitRows.toLocaleString('zh-CN') }} 行</span>
      <span v-if="progress?.skippedRows" class="attention">跳过 {{ progress.skippedRows.toLocaleString('zh-CN') }} 行待补读</span>
      <span v-if="progress?.loadedRows">已读明细 {{ progress.loadedRows.toLocaleString('zh-CN') }} 行</span>
      <span v-if="progress?.fallbackPages">整页重读 {{ progress.fallbackPages }} 页</span>
      <span v-if="progress?.retries">重试 {{ progress.retries }} 次</span>
      <span v-if="progress?.renewals">重新认证 {{ progress.renewals }} 次</span>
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
      {{ progress.failedPage.scope }} · 第 {{ progress.failedPage.batch }} / {{ progress.failedPage.batches }} 批 · 第 {{ progress.failedPage.page }} 页 · {{ progress.failedPage.action }}
    </p>
    <div v-if="live && progress?.pending.length" class="page-reads">
      <span v-for="page in progress.pending" :key="page.scope">
        {{ page.scope }} · 第 {{ page.page }} 页<template v-if="page.batches"> · 第 {{ page.batch }} / {{ page.batches }} 批</template><template v-if="page.action"> · {{ page.action }}</template> · 已用 {{ duration(page.elapsedMs + tick) }}
      </span>
    </div>
    <p v-if="delayed" class="attention">暂时无法刷新状态，当前显示上次读取结果。请检查网络或点击「刷新状态」。</p>
    <p v-else-if="slow && progress" class="attention">已连续 {{ duration(progress.idleMs + tick) }} 未读到下一页，正在等待 U9C 返回。整轮成功后才更新快照。</p>
    <p v-else-if="live && !progress">暂未取得本轮分阶段数据，页面会自动刷新。请勿重复启动同步。</p>
    <div v-if="visibleStages?.length" class="stage-list" aria-label="各阶段用时">
      <div v-for="stage in visibleStages" :key="stage.name" :class="{ current: live && stage.name === progress?.stage }">
        <span>{{ stage.name }}</span>
        <b>{{ duration(stage.elapsedMs + (live && stage.name === progress?.stage ? tick : 0)) }}</b>
        <small v-if="stage.pages">{{ stage.pages }} 页 · {{ stage.rows.toLocaleString('zh-CN') }} 行</small>
      </div>
    </div>
    <p v-if="progress?.fullCheckHours">每 {{ progress.fullCheckHours }} 小时全量复核一次。断点续传直接复用已保存的页，跳过失败页后继续读取，补齐后更新快照。</p>
    <p v-if="progress && progress.pages">原始记录包含版本核对、多路匹配和关联补查，去重后才计入快照。各阶段用时包含该阶段的并行查询。</p>
  </section>
</template>

<style scoped>
.procurement-progress {
  display: grid;
  gap: 10px;
  font-size: var(--pdm-font-size-body);
  font-variant-numeric: tabular-nums;
  padding: 14px 0;
  border-block: 1px solid var(--pdm-border-soft);
}
.progress-head, .page-reads { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 18px }
.progress-head strong, .current { color: var(--el-color-primary) }
.stage-list small { font-size:var(--pdm-font-size-caption); color:var(--pdm-muted) }
.stage-list { display: grid; grid-template-columns: repeat(auto-fit, minmax(114px, 1fr)); gap: 6px }
.stage-list > div { display: grid; align-content: start; gap: 4px; background: var(--pdm-table-header); border-radius: 8px; padding: 8px 10px }
.stage-list > .current { background: var(--el-color-primary-light-9); box-shadow: inset 0 0 0 1px var(--el-color-primary) }
p { margin: 0; color: var(--pdm-muted); font-size: var(--pdm-font-size-caption); line-height: 1.5 }
.attention { color: var(--pdm-orange); font-size: var(--pdm-font-size-body) }
.page-gaps summary { cursor: pointer; color: var(--pdm-orange) }
.page-gaps p { margin-top: 6px; overflow-wrap: anywhere; font-size: var(--pdm-font-size-body) }
</style>
