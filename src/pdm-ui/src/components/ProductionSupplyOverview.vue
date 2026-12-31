<script setup lang="ts">
import { computed, ref, watch, type Component } from 'vue'
import { CalendarClock, ChartNoAxesCombined, CircleAlert, CircleCheck, ClipboardCheck, ClipboardList, Clock3, Layers3, PackageCheck, Truck } from '@lucide/vue'
import type { SupplyBottleneck, SupplyProjectSummary } from '../productionSupply'
import { deliveryFilters, deliveryProjectMatches, deliveryRate, deliveryRollup, projectReady, type DeliveryFilter } from '../supplyDeliveryOverview'
import { u9UnitName } from '../u9Units'
import '../styles/production-supply-overview.css'

const props = defineProps<{ projects: SupplyProjectSummary[]; kit: boolean; loading: boolean }>()
defineEmits<{ project: [code: string] }>()

const filter = ref<DeliveryFilter>('全部项目')
const expanded = ref('')
const report = computed(() => deliveryRollup(props.projects))
const hasOverview = computed(() => props.projects.some(project => project.overview))
const today = computed(() => props.projects.find(project => project.overview)?.overview?.today)
const attention = computed(() => props.projects.filter(project => !projectReady(project))
  .sort((a, b) => (b.overview?.counts.overdue ?? 0) - (a.overview?.counts.overdue ?? 0)
    || (b.overview?.counts.urgentOpen ?? 0) - (a.overview?.counts.urgentOpen ?? 0)
    || b.drawings - b.ready - (a.drawings - a.ready))[0])
const views = computed(() => props.projects.filter(project => deliveryProjectMatches(project, filter.value))
  .sort((a, b) => {
    const risk = (b.overview?.counts.overdue ?? 0) - (a.overview?.counts.overdue ?? 0)
    if (!props.kit) return risk || a.project.localeCompare(b.project, 'zh-CN', { numeric: true })
    return Number(projectReady(a)) - Number(projectReady(b))
      || a.ready / Math.max(1, a.drawings) - b.ready / Math.max(1, b.drawings)
      || risk || a.project.localeCompare(b.project, 'zh-CN', { numeric: true })
  }))
watch(() => props.kit, () => { filter.value = '全部项目'; expanded.value = '' })
watch(filter, () => { expanded.value = '' })

interface DeliveryCard {
  title: string
  icon: Component
  value: number | string
  hint: string
  unit?: string
  tone?: string
  filter?: DeliveryFilter
  project?: string
}

const cards = computed<DeliveryCard[]>(() => {
  const r = report.value
  const c = r.counts
  return props.kit ? [
    { title: '在跟项目', icon: Layers3, value: props.projects.length, unit: '个', hint: '当前筛选范围', filter: '全部项目' },
    { title: '已齐套项目', icon: PackageCheck, value: r.readyProjects, unit: '个', hint: '有效图号全部验收且无暂停或冻结', filter: '已齐套' },
    { title: '综合齐套率', icon: ChartNoAxesCombined, value: deliveryRate(r.ready, r.drawings), hint: '已齐套 ' + r.ready + ' / 有效图号 ' + r.drawings },
    { title: '待完成图号', icon: ClipboardList, value: r.drawings - r.ready, unit: '个', hint: '同图号仍有未完成外协批次', filter: '待完成' },
    { title: '延期批次', icon: Clock3, value: c.overdue, unit: '批', hint: '首交或返工重交已过承诺日', tone: 'is-danger', filter: '已延期' },
    { title: '优先跟进项目', icon: CircleAlert, value: attention.value?.project || '—',
      hint: attention.value ? '延期 ' + (attention.value.overview?.counts.overdue ?? 0) + ' 批 · 齐套 ' + deliveryRate(attention.value.ready, attention.value.drawings) : '当前无待完成项目',
      tone: attention.value?.overview?.counts.overdue ? 'is-warning' : '', project: attention.value?.project },
  ] : [
    { title: '有效批次', icon: ClipboardList, value: c.batches, unit: '批', hint: '另有暂停或冻结 ' + r.held + ' 批', filter: '全部项目' },
    { title: '待完成', icon: Truck, value: c.batches - c.completed, unit: '批', hint: '加急未完成 ' + c.urgentOpen + ' 批', filter: '待完成' },
    { title: '已延期', icon: Clock3, value: c.overdue, unit: '批', hint: '首交或重交已过承诺日', tone: c.overdue ? 'is-danger' : '', filter: '已延期' },
    { title: '临期', icon: CalendarClock, value: c.dueToday + c.dueThree + c.dueWeek, unit: '批',
      hint: '今日 ' + c.dueToday + ' · 1–3 天 ' + c.dueThree + ' · 4–7 天 ' + c.dueWeek, tone: c.dueToday + c.dueThree ? 'is-warning' : '', filter: '临期' },
    { title: '待确认交期', icon: CircleAlert, value: c.unconfirmed, unit: '批', hint: '首交或重交还未承诺', tone: c.unconfirmed ? 'is-warning' : '', filter: '待确认交期' },
    { title: '已验收', icon: CircleCheck, value: c.completed, unit: '批', hint: '批次验收率 ' + deliveryRate(c.completed, c.batches) },
    { title: '资料完整率', icon: ClipboardCheck, value: deliveryRate(c.completeData, c.batches), hint: '资料待补 ' + (c.batches - c.completeData) + ' 批', filter: '资料待补' },
    { title: '最新承诺兑现率', icon: ChartNoAxesCombined, value: deliveryRate(r.latest.onTime, r.latest.sample),
      hint: '原始准交率 ' + deliveryRate(r.original.onTime, r.original.sample) + ' · 到货样本 ' + r.latest.sample + ' 批' },
  ]
})
function toggleProject(code: string) { expanded.value = expanded.value === code ? '' : code }
function selectFilter(next: DeliveryFilter) { filter.value = next }
function projectStatus(project: SupplyProjectSummary) {
  if (projectReady(project)) return '已齐套'
  if (project.held && project.ready === project.drawings) return '有暂停或冻结'
  return project.overview?.counts.overdue ? '有延期' : '未齐套'
}
const bottleneckStatus = (row: SupplyBottleneck) => row.status === '待确认' ? '待确认交期' : row.status
</script>

<template>
  <div class="supply-overview">
    <div class="supply-overview__scope" aria-live="polite">
      <span>非标件外协 · {{ projects.length }} 个项目</span>
      <time v-if="today" :datetime="today">统计日期 {{ today }}</time>
    </div>
    <div v-if="hasOverview" class="supply-overview__cards pdm-stat-row--100">
      <component v-for="card in cards" :key="card.title" :is="card.filter || card.project ? 'button' : 'article'"
        class="pdm-stat-card" :class="[card.tone, { 'supply-overview__project-card': card.project }]"
        :type="card.filter || card.project ? 'button' : undefined" :aria-pressed="card.filter ? filter === card.filter : undefined"
        @click="card.project ? $emit('project', card.project) : card.filter && selectFilter(card.filter)">
        <span class="pdm-stat-card__label"><i class="pdm-stat-card__icon" aria-hidden="true"><component :is="card.icon" :size="15" /></i>{{ card.title }}</span>
        <strong>{{ card.value }}<small v-if="card.unit">{{ card.unit }}</small></strong>
        <em class="pdm-stat-card__detail">{{ card.hint }}</em>
      </component>
    </div>

    <section class="supply-overview__projects" :aria-label="kit ? '项目齐套明细' : '项目交付明细'">
      <header class="pdm-toolbar supply-overview__section-head">
        <h3>{{ kit ? '项目齐套明细' : '项目交付明细' }}</h3>
        <select v-model="filter" aria-label="筛选项目交付状态">
          <option v-for="item in deliveryFilters" :key="item">{{ item }}</option>
        </select>
        <span>{{ views.length }} 个项目</span>
      </header>
      <div class="pdm-column-scroll supply-overview__table">
        <table data-pdm-min-width="980" aria-label="项目外协交付统计">
          <thead><tr>
            <th scope="col">项目号</th><th scope="col">项目名称</th>
            <template v-if="kit">
              <th scope="col">有效图号</th><th scope="col">已齐套</th><th scope="col">未齐套</th><th scope="col">齐套率</th>
            </template>
            <template v-else>
              <th scope="col">有效批次</th><th scope="col">已验收</th><th scope="col">外协交付</th><th scope="col">状态</th>
            </template>
            <th scope="col">交期预警</th><th scope="col">最晚承诺</th><th scope="col">暂停或冻结</th><th scope="col">操作</th>
          </tr></thead>
          <tbody v-for="project in views" :key="project.project">
            <tr>
              <td>{{ project.project }}</td><td :title="project.name">{{ project.name }}</td>
              <template v-if="kit">
                <td>{{ project.drawings }}</td><td>{{ project.ready }}</td><td>{{ project.drawings - project.ready }}</td>
                <td>
                  <progress v-if="project.drawings" :max="project.drawings" :value="project.ready" :aria-label="project.project + '齐套率'" />
                  {{ deliveryRate(project.ready, project.drawings) }}
                  <small v-if="project.overview">{{ project.overview.suppliers.length }} 家供应商 · {{ projectStatus(project) }}</small>
                </td>
              </template>
              <template v-else>
                <td>{{ project.overview?.counts.batches ?? '—' }}</td><td>{{ project.overview?.counts.completed ?? '—' }}</td>
                <td>
                  <div v-for="total in project.totals" :key="total.unit" class="supply-overview__quantity">
                    <span>{{ total.delivered }} / {{ total.required }} {{ u9UnitName(total.unit) }}</span>
                    <small>
                      <progress v-if="total.required > 0" :max="total.required" :value="total.delivered" :aria-label="u9UnitName(total.unit) + '交付进度'" />
                      {{ deliveryRate(total.delivered, total.required) }}
                    </small>
                    <small>待交 {{ total.required - total.delivered }} · 合格 {{ total.qualified }}<template v-if="total.conceded"> · 让步 {{ total.conceded }}</template></small>
                  </div>
                  <span v-if="!project.totals.length">—</span>
                </td>
                <td>{{ projectStatus(project) }}</td>
              </template>
              <td class="supply-overview__risk-cell">
                <template v-if="project.overview">
                  <span v-if="project.overview.counts.overdue" class="supply-overview__late">延期 {{ project.overview.counts.overdue }}</span>
                  <span v-if="project.overview.counts.dueToday + project.overview.counts.dueThree + project.overview.counts.dueWeek">临期 {{ project.overview.counts.dueToday + project.overview.counts.dueThree + project.overview.counts.dueWeek }}</span>
                  <span v-if="project.overview.counts.unconfirmed">待确认 {{ project.overview.counts.unconfirmed }}</span>
                  <span v-if="project.overview.counts.urgentOpen">加急 {{ project.overview.counts.urgentOpen }}</span>
                  <span v-if="!(project.overview.counts.overdue || project.overview.counts.dueToday || project.overview.counts.dueThree ||
                    project.overview.counts.dueWeek || project.overview.counts.unconfirmed || project.overview.counts.urgentOpen)">—</span>
                </template>
                <span v-else>—</span>
              </td>
              <td>{{ project.overview?.latestPromise || '—' }}</td><td>{{ project.held }}</td>
              <td><div class="production-list__actions">
                <button v-if="project.overview?.bottlenecks.length" :aria-expanded="expanded === project.project"
                  @click="toggleProject(project.project)">{{ expanded === project.project ? '收起' : '查看瓶颈' }}</button>
                <button @click="$emit('project', project.project)">查看主表</button>
              </div></td>
            </tr>
            <tr v-if="expanded === project.project && project.overview" class="supply-overview__drill">
              <td colspan="10">
                <div class="supply-overview__drill-head">
                  <h4>{{ project.project }} 瓶颈批次</h4>
                  <span>显示 {{ project.overview.bottlenecks.length }} / {{ project.overview.counts.batches - project.overview.counts.completed }} 批</span>
                  <span v-if="project.overview.owners.length">分管人员 {{ project.overview.owners.join('、') }}</span>
                </div>
                <table aria-label="瓶颈批次">
                  <thead><tr><th scope="col">物料名称</th><th scope="col">图号 / 版次</th><th scope="col">供应商 / 分管人员</th>
                    <th scope="col">承诺交期</th><th scope="col">交期状态</th><th scope="col">未验收</th><th scope="col">制造状态</th>
                  </tr></thead>
                  <tbody><tr v-for="row in project.overview.bottlenecks" :key="row.lotId">
                    <td>{{ row.name }}</td><td>{{ row.drawing || '—' }} {{ row.revision }}<small>{{ row.package }}</small></td>
                    <td>{{ row.supplier }}<small>{{ row.owner }}</small></td><td>{{ row.promise || '—' }}</td>
                    <td :class="{ 'supply-overview__late': row.delayDays }">{{ bottleneckStatus(row) }}<small v-if="row.delayDays">{{ row.delayDays }} 天</small></td>
                    <td>{{ row.remaining }} {{ u9UnitName(row.unit) }}</td><td>{{ row.stage }}</td>
                  </tr></tbody>
                </table>
              </td>
            </tr>
          </tbody>
        </table>
        <p v-if="!views.length" class="pdm-empty-info">{{ loading ? '正在汇总外协数据…' : '暂无符合条件的外协记录' }}</p>
      </div>
    </section>

    <div v-if="!kit && hasOverview" class="supply-overview__analysis">
      <section aria-label="延期较多的供应商">
        <h3>延期较多的供应商</h3>
        <table><thead><tr><th scope="col">供应商</th><th scope="col">延期 / 批次</th><th scope="col">延期率</th></tr></thead>
          <tbody><tr v-for="row in report.suppliers" :key="row.supplier"><td>{{ row.supplier }}</td>
            <td>{{ row.overdue }} / {{ row.batches }}</td><td>{{ deliveryRate(row.overdue, row.batches) }}</td>
          </tr><tr v-if="!report.suppliers.length"><td colspan="3" class="pdm-empty-info">暂无供应商延期</td></tr></tbody>
        </table>
      </section>
      <section aria-label="延期批次异常">
        <h3>延期批次异常</h3>
        <table><thead><tr><th scope="col">已登记异常类型</th><th scope="col">延期批次</th></tr></thead>
          <tbody><tr v-for="row in report.delays" :key="row.category"><td>{{ row.category }}</td><td>{{ row.count }}</td></tr>
            <tr v-if="!report.delays.length"><td colspan="2" class="pdm-empty-info">暂无延期记录</td></tr></tbody>
        </table>
      </section>
      <section aria-label="近月下发项目">
        <h3>近月下发项目</h3>
        <table><thead><tr><th scope="col">图纸下发月份</th><th scope="col">项目数</th><th scope="col">含加急</th></tr></thead>
          <tbody><tr v-for="row in report.months" :key="row.month"><td>{{ row.month }}</td><td>{{ row.projects }}</td><td>{{ row.urgent }}</td></tr>
            <tr v-if="!report.months.length"><td colspan="3" class="pdm-empty-info">暂无图纸下发月份</td></tr></tbody>
        </table>
      </section>
    </div>
  </div>
</template>
