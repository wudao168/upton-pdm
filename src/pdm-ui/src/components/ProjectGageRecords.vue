<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { requestJson } from '../api'
import { gageProjectSavedEvent, readSavedGage, type GageSummary, type SavedGage, type Study } from '../gageStudy'
import { analyzeGrr, grrProjectSavedEvent, type GrrResult, type GrrStudy } from '../designTools/grrStudy'
import type { ProjectReport, ProjectReportPage, useProjectGageReports } from '../projectGageReports'
import GageStudy from './GageStudy.vue'
import GrrStudyReport from './GrrStudyReport.vue'

const props = defineProps<{
  projectId: string
  projectCode: string
  token: string
  title: string
  grr: boolean
  revision: number
  reports: ReturnType<typeof useProjectGageReports>
}>()
const cell = ref<HTMLElement>()
const firstPage = ref<ProjectReportPage>()
const otherPage = ref<ProjectReportPage>()
const page = ref(0)
const current = computed(() => page.value ? otherPage.value : firstPage.value)
const latest = computed(() => firstPage.value?.items[0])
const loading = ref(false)
const error = ref('')
const listOpen = ref(false)
const pending = ref(false)
const dialog = ref(false)
const selected = ref<{ study: Study; summary: GageSummary }>()
const selectedGrr = ref<{ study: GrrStudy; summary: GageSummary; result: GrrResult }>()
const url = computed(() => '/api/projects/' + encodeURIComponent(props.projectId) + '/quality-acceptance/' + (props.grr ? 'grr-records' : 'gage-records'))
const label = computed(() => props.projectCode + ' · ' + props.title)
const savedEvent = props.grr ? grrProjectSavedEvent : gageProjectSavedEvent
let listRequest: AbortController | undefined, detailRequest: AbortController | undefined

function metadata(row: ProjectReport) {
  const date = new Date(row.saved.replace(/Z?$/, 'Z'))
  return [row.title, row.author || '姓名待补充', date.toLocaleString('zh-CN')].join(' · ')
}

async function load(next: number) {
  listRequest?.abort()
  const request = new AbortController()
  listRequest = request
  loading.value = true
  error.value = ''
  try {
    const result = await props.reports.read(url.value, next, props.token, request.signal)
    if (!result || request.signal.aborted) return
    if (next === 0) firstPage.value = result
    else otherPage.value = result
    page.value = next
  } catch {
    if (!request.signal.aborted) {
      if (!next) firstPage.value = undefined
      error.value = '无法读取分析报告，请核对权限或刷新重试。'
    }
  } finally {
    if (listRequest === request) loading.value = false
  }
}

function showList() {
  error.value = ''
  page.value = 0
  listOpen.value = true
}

function closeList() {
  detailRequest?.abort()
  listRequest?.abort()
  error.value = ''
}

async function open(row: ProjectReport) {
  detailRequest?.abort()
  const request = new AbortController()
  detailRequest = request
  pending.value = true
  error.value = ''
  try {
    const record = await requestJson<SavedGage>(url.value + '/' + row.ownerId + '/' + row.id, { cache: 'no-store', signal: request.signal }, props.token)
    if (request.signal.aborted) return
    if (record.summary.id !== row.id || record.summary.projectId !== props.projectId) throw Error()
    if (props.grr) {
      const study = JSON.parse(record.content) as GrrStudy
      const result = analyzeGrr(study).result
      if (!result || study.revision !== 1 || study.id !== record.summary.id) throw Error()
      selectedGrr.value = { study, summary: record.summary, result }
    } else selected.value = { study: readSavedGage(record), summary: record.summary }
    dialog.value = true
  } catch {
    if (!request.signal.aborted) error.value = '无法打开该报告，请核对项目及查看权限。'
  } finally {
    if (detailRequest === request) pending.value = false
  }
}

const refresh = ref(0)
function saved(event: Event) {
  if ((event as CustomEvent<string>).detail === props.projectId) refresh.value++
}
watch([cell, url, () => props.token, () => props.revision, refresh], ([element], _, cleanup) => {
  firstPage.value = otherPage.value = undefined
  selected.value = selectedGrr.value = undefined
  listOpen.value = dialog.value = pending.value = false
  error.value = ''
  page.value = 0
  if (!element) return
  const stop = props.reports.whenVisible(element, () => void load(0))
  cleanup(() => {
    stop?.()
    listRequest?.abort()
    detailRequest?.abort()
  })
})
window.addEventListener(savedEvent, saved)
onBeforeUnmount(() => window.removeEventListener(savedEvent, saved))
</script>

<template>
  <div ref="cell" class="project-report-cell" :aria-busy="loading || pending">
    <button v-if="error && !listOpen" type="button" class="pdm-text-action" :title="error" :aria-label="label + '，' + error + '重试'" @click="latest ? open(latest) : load(0)">重试</button>
    <template v-else-if="latest">
      <button type="button" class="pdm-text-action project-report-link" :title="metadata(latest)" :aria-label="'查看报告 ' + latest.title" :disabled="pending" @click="open(latest)"><span>{{ latest.title || title }}</span></button>
      <button v-if="firstPage && (firstPage.items.length > 1 || firstPage.more)" type="button" class="pdm-text-action" :title="'查看全部 ' + label" @click="showList">更多</button>
    </template>
    <span v-else>{{ loading ? '查询中…' : '—' }}</span>
  </div>
  <el-dialog v-if="listOpen" v-model="listOpen" :title="label" width="min(860px, 96vw)" append-to-body @close="closeList">
    <div class="gs-project-records">
      <p v-if="error" role="alert">{{ error }}</p>
      <div class="validation-plan__table-scroll">
        <table data-pdm-min-width="530">
          <thead><tr><th>报告名称</th><th>保存人</th><th>保存时间</th><th>操作</th></tr></thead>
          <tbody>
            <tr v-for="row in current?.items" :key="row.ownerId + row.id">
              <td>{{ row.title }}</td><td>{{ row.author || '姓名待补充' }}</td>
              <td>{{ new Date(row.saved.replace(/Z?$/, 'Z')).toLocaleString('zh-CN') }}</td>
              <td><button type="button" class="pdm-text-action" :disabled="pending || loading" @click="open(row)">查看报告</button></td>
            </tr>
          </tbody>
        </table>
      </div>
      <div v-if="page || current?.more" class="gs-line">
        <button type="button" class="pdm-secondary-action" :disabled="loading || !page" @click="page === 1 ? showList() : load(page-1)">上一页</button>第 {{ page+1 }} 页
        <button type="button" class="pdm-secondary-action" :disabled="loading || !current?.more" @click="load(page+1)">下一页</button>
      </div>
    </div>
  </el-dialog>
  <el-dialog v-if="dialog" v-model="dialog" :title="label" width="min(1450px, 96vw)" append-to-body destroy-on-close>
    <GageStudy v-if="selected" :project-report="selected" :token="token" author="" active/>
    <div v-if="selectedGrr" class="gs-root"><div class="gs-report">
      <GrrStudyReport :study="selectedGrr.study" :result="selectedGrr.result" :saved-at="selectedGrr.summary.saved"
        :document-number="'GRR-' + selectedGrr.summary.id.toUpperCase()"/>
    </div></div>
  </el-dialog>
</template>

<style scoped>
.project-report-cell { display:grid; grid-auto-flow:column; grid-template-columns:minmax(0,1fr); align-items:center; justify-items:center; min-width:0; gap:4px; }
.project-report-link { min-width:0; max-width:100%; color:var(--pdm-primary); }
.project-report-link span { display:block; min-width:0; max-width:100%; overflow:hidden; white-space:nowrap; text-overflow:ellipsis; }
</style>
