<script setup lang="ts">
import { computed, onMounted, ref, watch, useId } from 'vue'
import { Check, LayoutGrid, Search } from '@lucide/vue'
import type { OccupiedProject, StatusDetails } from './workshopStatus'

const props = defineProps<{
  rows: OccupiedProject[]
  focus: string
  details: StatusDetails
  planState: 'idle' | 'loading' | 'ready' | 'failed'
  day: string
  today: string
  search: string
  masked: boolean
  area: (count: number) => string
  readonly: boolean
  fullscreen: boolean
  disabled: boolean
}>()
const emit = defineEmits<{
  'update:search': [query: string]
  inspect: [id: string]
  manage: [item: OccupiedProject, append: boolean, batchKey?: string]
}>()
const list = ref<HTMLElement>()
const detail = ref<HTMLElement>()
const detailId = useId()
const item = computed(() => props.rows.find(row => row.id === props.focus))
const current = computed(() => props.details.get(props.focus))
const personnel = [
  { key: 'managerName', role: '项目经理' },
  { key: 'mechanicalAssemblyName', role: '机械装配负责人' },
  { key: 'electricalAssemblyName', role: '电气装配负责人' },
] as const
const late = computed(() => props.rows.filter(r => r.urgency === 'late').length)
const soon = computed(() => props.rows.filter(r => r.urgency === 'soon').length)
const todayView = computed(() => props.today === props.day)
const phase = (item: OccupiedProject) => !todayView.value
  ? (item.start > props.today ? '已预约' : '场地占用')
  : props.details.get(item.id)?.stage || (props.planState === 'loading' ? '读取计划中' : '在场')
const planMessage = computed(() => props.planState === 'loading' ? '正在读取项目计划…'
  : props.planState === 'failed' ? '项目计划暂时无法读取，可刷新重试。' : '暂无可查看的项目计划。')

// Scroll the list independently. The map, summary and selected project stay in place.
function reveal() {
  const panel = list.value
  const selected = panel?.querySelector<HTMLElement>('.ws-open')
  if (!panel || !selected || panel.scrollHeight <= panel.clientHeight) return
  const bounds = panel.getBoundingClientRect(), card = selected.getBoundingClientRect()
  // Rectangles include the TV display scale, scrollTop uses local CSS pixels.
  const scale = bounds.height / panel.clientHeight || 1
  if (card.top < bounds.top || card.height >= bounds.height) panel.scrollTop += (card.top - bounds.top) / scale
  else if (card.bottom > bounds.bottom) panel.scrollTop += (card.bottom - bounds.bottom) / scale
}
watch([() => props.focus, () => props.search, current], reveal, { flush: 'post' })
watch(() => props.focus, () => { if (detail.value) detail.value.scrollTop = 0 }, { flush: 'post' })
onMounted(reveal)
</script>

<template>
  <section ref="detail" :id="detailId" class="wm-card ws-data" aria-label="项目详情" :style="{ '--ws-color': item?.color }">
    <div v-if="item" class="ws-record">
      <div class="ws-row">
        <div class="ws-heading">
          <strong>项目详情</strong>
          <i aria-hidden="true"></i>
          <b>{{ item.project.name || item.project.code }}</b>
          <small v-if="item.project.name && item.project.code">{{ item.project.code }}</small>
        </div>
        <div class="ws-summary">
          <b>{{ item.cells.length }} 格 · {{ area(item.cells.length) }}</b>
          <div class="ws-controls">
            <slot name="tour" />
            <div v-if="!readonly && (item.manageKey || item.project.canAssign)" class="ws-ops">
              <button v-if="item.manageKey" type="button" :disabled="disabled" @click="emit('manage', item, false)">管理占用</button>
              <button v-if="item.project.canAssign" type="button" :disabled="disabled" data-pdm-primary @click="emit('manage', item, true)">追加场地</button>
            </div>
          </div>
        </div>
      </div>
      <small>{{ item.positions.map(p => p.name + ' ' + area(p.count)).join('　') }}</small>
      <div class="ws-fields">
        <span><small>项目负责人</small>{{ item.project.managerName || '姓名待补充' }}</span>
        <span><small>项目阶段</small>{{ phase(item) }}</span>
        <span><small>{{ item.entries.length > 1 ? '最早进场' : '进场日期' }}</small>{{ item.start }}</span>
        <span><small>{{ item.entries.length > 1 ? '最近预计释放' : '预计释放' }}</small>{{ item.end || '未设置' }}</span>
        <template v-if="current?.scheduled && todayView">
          <span><small>项目进度</small>{{ current.percent == null ? '待补充' : current.percent + '%' }}</span>
          <span><small>装配任务</small>{{ current.assembly || '待补充' }}</span>
          <span class="ws-wide"><small>下一节点</small>{{ current.milestone || '暂无计划节点' }}</span>
          <span v-if="current.next && current.next !== current.milestone" class="ws-wide"><small>近期任务</small>{{ current.next }}</span>
        </template>
      </div>
      <small v-if="todayView && !current">{{ planMessage }}</small>
      <div v-if="current && todayView && (current.openIssues || current.risks.length)" class="ws-alert">
        <span v-if="current.openIssues">未关闭 OPL {{ current.openIssues }} 项</span>
        <span v-if="current.risks.length">未关闭风险 {{ current.risks.length }} 项 · {{ current.risks.join('、') }}</span>
      </div>
      <div v-if="item.urgency === 'late'" class="ws-alert late">已过预计释放日，仍有场地占用。</div>
      <details v-if="item.entries.length > 1" :key="item.id">
        <summary>分配明细（{{ item.entries.length }} 批）</summary>
        <div v-for="entry in item.entries" :key="entry.id" class="ws-batch">
          <div class="ws-row">
            <span>{{ area(entry.cells.length) }} · {{ entry.startDate }} 至 {{ entry.expectedReleaseDate || '未设置' }}</span>
            <button v-if="!readonly && entry.manageable" type="button" :disabled="disabled"
              @click="emit('manage', item, false, entry.cells[0])">查看占用</button>
          </div>
          <small v-if="entry.remark">{{ entry.remark }}</small>
        </div>
      </details>
      <span v-else-if="item.entries[0]?.remark">{{ item.entries[0].remark }}</span>
    </div>
    <div v-else class="ws-record">
      <div class="ws-row"><strong>项目详情</strong><slot name="tour" /></div>
      <small>{{ search ? '没有匹配的项目详情' : '暂无可显示的项目详情' }}</small>
    </div>
  </section>
  <section class="wm-card ws-status" aria-label="在场项目">
    <div class="ws-row">
      <strong>{{ todayView ? '在场项目' : '项目占用' }} · {{ rows.length }}</strong>
      <el-input v-if="!fullscreen && (rows.length || search)" :model-value="search" type="search" :prefix-icon="Search"
        clearable aria-label="查找已占项目" placeholder="项目/客户" title="搜索主项目号、项目名称、客户名称或事业部"
        @update:model-value="emit('update:search', $event)" />
    </div>
    <div v-if="rows.length" class="ws-info">
      <span :class="{ late }">释放逾期 {{ late }}</span>
      <span :class="{ soon }">3 天内到期 {{ soon }}</span>
    </div>
    <div v-else class="ws-empty">
      <LayoutGrid :size="23" aria-hidden="true" />
      {{ search ? '未找到匹配的项目' : masked ? '暂无可查看的项目' : '当前日期暂无项目占用' }}
    </div>
    <div v-if="rows.length" ref="list" class="ws-list" :class="{ 'is-paired': rows.length > 1 }">
      <article v-for="item in rows" :key="item.id" class="ws-item" :class="{ 'ws-open': item.id === focus }"
        :style="{ '--ws-color': item.color }">
        <button type="button" class="ws-project" :disabled="disabled" :aria-pressed="item.id === focus"
          :aria-controls="detailId" @click="emit('inspect', item.id)">
          <i aria-hidden="true"></i>
          <span class="ws-name">
            <span class="ws-title">
              <small v-if="item.project.name && item.project.code">{{ item.project.code }}</small>
              <b>{{ item.project.name || item.project.code }}</b>
            </span>
            <span class="ws-field">{{ item.project.customerName || '—' }}</span>
            <span class="ws-meta">
              <span class="ws-team">
                <span>{{ item.project.executionUnitName || '待分配' }}</span>
                <template v-for="person in personnel" :key="person.key">
                  <span v-if="item.project[person.key] && item.project[person.key] !== '姓名待补充'"
                    :aria-label="person.role + ' ' + item.project[person.key]">{{ item.project[person.key] }}</span>
                </template>
              </span>
              <span class="ws-field ws-delivery"><small>交货日期</small>{{ item.project.deliveryDate || '待补充' }}</span>
            </span>
            <small v-if="item.urgency" :class="item.urgency">场地释放 · {{ item.dueText }}</small>
          </span>
          <Check v-if="item.id === focus" class="ws-check" :size="14" aria-hidden="true" />
        </button>
      </article>
    </div>
  </section>
</template>

<style scoped>
.ws-data, .ws-status { display:grid; grid-template-columns:minmax(0,1fr); overflow-wrap:anywhere; }
.ws-data {
  container: project-detail / inline-size; box-sizing:border-box; flex:none; height:170px;
  overflow:auto; scrollbar-width:thin; grid-template-rows:minmax(max-content,1fr);
}
.ws-record { display:flex; flex-direction:column; gap:6px; min-width:0; }
.ws-heading { display:flex; flex-wrap:wrap; align-items:center; gap:7px; min-width:0; }
.ws-heading strong { margin-right:5px; }
.ws-title small, .ws-heading small { font-weight:700; }
.ws-status { container: project-status / inline-size; grid-template-rows:auto auto minmax(0,1fr); align-content:start; min-height:0; }
.ws-list { min-height:0; overflow:auto; overscroll-behavior:contain; scrollbar-width:thin; }
@container (min-width: 675px) {
  .ws-status { min-height:160px; }
}
.ws-row,.ws-info,.ws-summary,.ws-controls,.ws-ops { display:flex; align-items:center; gap:8px; flex-wrap:wrap; }
.ws-row { justify-content: space-between; }
.ws-record > .ws-row { row-gap:4px; }
.ws-row :deep(.el-input) { width:150px; }
.ws-info { gap:16px; margin:7px 0; color:var(--pdm-text-soft); font-size:var(--pdm-font-size-caption); }
.ws-alert.late, .ws-status .ws-item .late, .ws-status .ws-info .late { color:var(--pdm-danger); }
.ws-status .ws-item .soon,.ws-status .ws-info .soon,.ws-alert { color:var(--pdm-warning, var(--el-color-warning-dark-2)); }
.ws-empty { display:grid; justify-items:center; gap:10px; padding:26px 4px; color:var(--pdm-text-soft); }
.ws-item { border-top:1px solid var(--wl-edge); padding:3px 0; }
.ws-item .ws-project {
  display:grid !important; grid-template-columns:11px minmax(0,1fr) 14px; gap:9px; align-items:start;
  width:100% !important; height:auto !important; min-height:48px; max-width:none !important; padding:6px 5px !important;
  border-radius:10px !important; border:none !important; background:transparent; color:inherit; white-space:normal !important; text-align:left;
}
.ws-item .ws-project:hover { background:var(--pdm-theme-accent-soft); }
.ws-open .ws-project { background:color-mix(in srgb,var(--ws-color) 11%,transparent); }
.ws-project:focus-visible { outline:2px solid var(--pdm-theme-accent); outline-offset:-2px; }
.ws-name,.ws-fields span,.ws-batch { display:grid; gap:4px; min-width:0; }
.ws-name { line-height:1.5; overflow-wrap:anywhere; }
.ws-title,.ws-meta { display:flex; flex-wrap:wrap; align-items:baseline; justify-content:space-between; gap:4px 10px; }
.ws-title b { font-size:var(--pdm-font-size-heading); }
.ws-team { display:flex; flex-wrap:wrap; align-items:baseline; gap:3px 10px; min-width:0; }
.ws-team span { min-width:0; overflow-wrap:anywhere; }
.ws-field { display:flex; gap:6px; align-items:baseline; min-width:0; }
.ws-field small,.ws-delivery { flex:none; white-space:nowrap; }
.ws-project i { margin-top:3px; }
.ws-check { margin-top:2px; color:var(--pdm-text); }
.ws-heading i, .ws-project i { flex:none; display:block; width:11px; height:11px; background:var(--ws-color); border-radius:3px; }
.ws-open .ws-project i { box-shadow:0 0 0 3px color-mix(in srgb,var(--ws-color) 19%, transparent); }
.ws-fields { display:grid; grid-template-columns: repeat(2,minmax(0,1fr)); gap:8px; }
.ws-wide { grid-column:1/-1; }
.ws-alert,.ws-batch { display:grid; gap:4px; font-size:var(--pdm-font-size-caption); }
.ws-batch { padding:5px 0; }
.ws-summary { margin-left:auto; }
.ws-summary, .ws-controls { justify-content:flex-end; gap:12px; }
.ws-controls:empty { display:none; }
@container project-detail (max-width:560px) {
  .ws-summary, .ws-controls { gap:5px; }
  .ws-summary > b { font-size:var(--pdm-font-size-caption); }
}
.ws-ops { justify-content:flex-end; }
.ws-data summary { cursor:pointer; color:var(--pdm-link); }
.ws-data button { height:28px; width:80px; border-radius:999px; color:var(--pdm-text); border:1px solid var(--wl-edge); background:var(--pdm-surface); }
@container project-status (min-width: 536px) {
  .ws-list.is-paired { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); column-gap:16px; }
  .is-paired .ws-item { display:grid; grid-template-columns:minmax(0,1fr); }
}
@container project-detail (min-width: 536px) {
  .ws-fields { grid-template-columns:repeat(4,minmax(0,1fr)); }
  .ws-fields .ws-wide { grid-column:span 2; }
}
</style>
