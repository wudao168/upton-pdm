<script setup lang="ts">
import { computed, defineAsyncComponent, ref, watch } from 'vue'
import { CalendarDays, Maximize, Minimize, RefreshCw, Moon, Sun, Layers } from '@lucide/vue'
import { useBoardPresentation } from '../useBoardPresentation'
import { useProjectBoards, type ReportAccess } from '../useProjectBoards'
import { projectPortfolio, designPortfolio } from '../projectBoards'
import { periodText, type Period } from '../portfolio'
import type { WorkbenchTab } from '../projectWorkbench'
import UnreleasedMaterials from './UnreleasedMaterials.vue'
import type { MaterialPendingLine } from '../unreleasedMaterials'
import PortfolioBoard from './PortfolioBoard.vue'
import '../styles/project-boards.css'

const props = defineProps<ReportAccess>()
const emit = defineEmits<{ locate: [id: string, line: MaterialPendingLine]; open: [projectId: string, tab: WorkbenchTab] }>()
const BusinessReport = defineAsyncComponent(() => import('./ProjectReportPage.vue'))
type Mode = 'project' | 'design' | 'report' | 'unreleased'
const mode = ref<Mode>('project')
const period = ref<Period>('current')
const filter = ref(0)
const panel = ref<HTMLElement>()
const dark = ref<boolean>()
const enabled = () => props.active !== false && mode.value !== 'report' && mode.value !== 'unreleased'
const { snapshot, error, loading, refresh } = useProjectBoards(props, enabled, () => period.value)
const { fullscreen, fullscreenError, toggleFullscreen } = useBoardPresentation(enabled, () => panel.value)
const darkMode = computed(() => dark.value ?? document.documentElement.dataset.pdmColorScheme === 'dark')
const timestamp = new Intl.DateTimeFormat('zh-CN', {
  timeZone: 'Asia/Shanghai', month:'2-digit', day:'2-digit', hour:'2-digit', minute:'2-digit', hourCycle:'h23',
})
const updated = computed(() => {
  const stamp = snapshot.value?.generatedAt
  return stamp ? timestamp.format(new Date(stamp)) : ''
})
const data = computed(() => {
  const s = snapshot.value
  if (!s) return
  return mode.value === 'project' ? projectPortfolio(s.project,filter.value)
    : designPortfolio(s.design,s.project.designTrend,filter.value)
})
const title = computed(() => mode.value === 'design' ? '设计看板' : '项目看板')
watch(mode, () => { filter.value = 0 })
watch([() => props.companyId, () => props.currentUsername], () => { mode.value = 'project' })
</script>

<template>
  <div class="board-workspace">
    <nav class="board-switch" aria-label="项目报表视图">
      <button type="button" :aria-pressed="mode === 'project'" @click="mode = 'project'">项目看板</button>
      <button type="button" :aria-pressed="mode === 'design'" @click="mode = 'design'">设计看板</button>
      <button type="button" :aria-pressed="mode === 'report'" @click="mode = 'report'">经营报表</button>
      <button type="button" :aria-pressed="mode === 'unreleased'" @click="mode = 'unreleased'">未发布物料</button>
    </nav>
    <UnreleasedMaterials v-if="mode === 'unreleased'" report :token="token" :company-id="companyId" :active="active" @locate="(id, row) => emit('locate', id, row)" />
    <BusinessReport v-else-if="mode === 'report'" v-bind="props" @open="(id, tab) => emit('open', id, tab)" />
    <section v-else ref="panel" :class="['focus-board', { 'is-night': darkMode }]" :aria-label="title" :aria-busy="loading">
      <div class="board-body report-segment">
        <header class="board-head">
          <h1>{{ title }}</h1>
          <div class="board-period" role="group" aria-label="趋势周">
            <button type="button" :aria-pressed="period === 'previous'" @click="period = 'previous'">上周</button>
            <button type="button" :aria-pressed="period === 'current'" @click="period = 'current'">本周</button>
          </div>
          <span v-if="snapshot" class="board-calendar" title="周切换影响趋势、按期率和按日排程，其余按当前快照汇总。">
            <CalendarDays />趋势周 {{ periodText(snapshot.weekStart) }}
          </span>
          <span v-if="data" class="board-scope"><Layers />{{ data.scope }}</span>
          <div class="board-tools">
            <span class="board-stamp" role="status">{{ loading || snapshot?.snapshotRefreshing ? '正在更新…' : updated ? '更新于 ' + updated : '' }}</span>
            <button type="button" :title="darkMode ? '浅色' : '深色'" @click="dark = !darkMode"><component :is="darkMode ? Sun : Moon" /></button>
            <button type="button" title="刷新" :disabled="loading || snapshot?.snapshotRefreshing" @click="refresh(true)"><RefreshCw /></button>
            <button type="button" :title="fullscreen ? '退出全屏' : '全屏'" @click="toggleFullscreen"><component :is="fullscreen ? Minimize : Maximize" /></button>
          </div>
        </header>
        <div v-if="fullscreenError" role="alert">{{ fullscreenError }}</div>
        <div v-if="error" role="alert" class="board-empty">{{ error }}</div>
        <div v-else-if="!data || !snapshot" role="status" class="board-empty">正在读取授权范围内的看板数据…</div>
        <template v-else>
          <div v-if="snapshot.snapshotRefreshFailed" role="status" class="board-warning">
            {{ updated ? '更新失败，当前为上次完整数据。' : '部分数据暂不可用。' }}请点击刷新重试。
          </div>
          <div v-if="!snapshot.generatedAt && snapshot.snapshotRefreshing" class="board-empty">正在生成报表快照…</div>
          <PortfolioBoard v-else v-model:filter="filter" :data="data" />
        </template>
      </div>
    </section>
  </div>
</template>
