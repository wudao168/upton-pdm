<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import { ElAutocomplete } from 'element-plus'
import { PdmApiError, requestJson } from '../api'
import { createClientUuid } from '../clientId'
import { showCalculatorPrintReport } from '../designTools/calculatorPrint'
import {
  analyzeGrr, bases, blankPart, defaultRule, grrApi, grrFields, grrMax, grrMetricLabels, grrOperatorLabel, grrProjectSavedEvent,
  grrVerdicts, leakFields, methods, newGrrStudy, specifications, validGrrReading, validateGrrReportDetails,
  type GrrPerson, type GrrStudy as Study, type SavedGrr,
} from '../designTools/grrStudy'
import { matchingReferences, type ReferenceSuggestion } from '../designTools/referenceSuggestions'
import type { GageSummary } from '../gageStudy'
import type { ProjectSummary } from '../types'
import UserSelect from './UserSelect'
import GageHistory from './GageHistory.vue'
import GageStudyDate from './GageStudyDate.vue'
import GrrStudyReport from './GrrStudyReport.vue'
import './gageStudy.css'

const props = defineProps<{ token: string; author: string; active: boolean; companyName?: string; projects?: readonly ProjectSummary[] }>()
const study = ref<Study>(newGrrStudy())
const saved = ref<GageSummary>()
const tab = ref('input')
const message = ref('')
const people = ref<GrrPerson[]>([])
const peopleError = ref('')
const peoplePending = ref(false)
const busy = ref(false)
const printing = ref(false)
const dirty = ref(false)
const pasteOpen = ref(false)
const buffer = ref('')
const printRoot = ref<HTMLElement>()
const analysis = computed(() => analyzeGrr(study.value))
const result = computed(() => analysis.value.result)
const validation = computed(() => study.value.date ? analysis.value.error : '请选择测试日期。')
const documentNumber = computed(() => saved.value ? 'GRR-' + saved.value.id.toUpperCase() : '未保存')
const columns = computed(() => study.value.operators.flatMap((_, operator) =>
  Array.from({ length: study.value.trials }, (_, trial) => ({ operator, trial }))))
const totalReadings = computed(() => study.value.parts.length * columns.value.length)
const personOptions = computed(() => {
  const options = new Map<string, GrrPerson & { inactive?: boolean }>(people.value.map(person => [person.id, person]))
  study.value.operators.forEach((id, index) => {
    if (id && !options.has(id)) options.set(id, { id, name: study.value.operatorNames[index] || '姓名待补充', inactive: true })
  })
  return [...options.values()]
})
const readMetric = (value: number | null | undefined) => value == null || !Number.isFinite(value) ? '—' : value.toFixed(2) + '%'
const symbol = (inclusive: boolean) => inclusive ? '≤' : '<'

const requests = { people: undefined as AbortController | undefined, action: undefined as AbortController | undefined }
async function loadPeople() {
  requests.people?.abort()
  const controller = requests.people = new AbortController()
  peoplePending.value = true
  peopleError.value = ''
  try {
    const options = await requestJson<GrrPerson[]>(grrApi + '/operators', { signal: controller.signal, cache: 'no-store' }, props.token)
    if (!controller.signal.aborted) people.value = options
  } catch {
    if (!controller.signal.aborted) peopleError.value = '无法读取本公司测量员，请检查网络和权限后重试。'
  } finally {
    if (requests.people === controller) peoplePending.value = false
  }
}
watch(() => props.token, (token, _, cleanup) => {
  people.value = []
  if (token) void loadPeople()
  cleanup(() => { requests.people?.abort(); requests.action?.abort() })
}, { immediate: true })

function setAuthor() {
  study.value.company = props.companyName || ''
  study.value.tester = props.author.trim() || '姓名待补充'
}
watch(() => [props.author, props.companyName], () => { if (!saved.value) setAuthor() }, { immediate: true })

function change(affectsResult = true) {
  if (saved.value) {
    saved.value = undefined
    study.value.id = createClientUuid()
    setAuthor()
  }
  if (affectsResult) {
    study.value.decision = ''
    study.value.note = ''
  }
  dirty.value = true
  message.value = ''
}
function standardChanged() {
  if (study.value.preset === 'standard') {
    const { basis, requireNdc } = study.value.rule
    study.value.rule = { ...defaultRule(basis), requireNdc }
  }
  change()
}
function editRule() {
  study.value.preset = 'custom'
  change()
}
function applyTemplate() {
  if (study.value.template === 'leak') {
    study.value.item ||= '泄漏率'
    study.value.unit ||= 'mL/min'
    study.value.spec = 'upper'
    study.value.rule.basis = 'tolerance'
    study.value.rule.requireNdc = false
  }
  change()
}
function setOperator(index: number, id: string) {
  study.value.operators[index] = id
  study.value.operatorNames[index] = personOptions.value.find(person => person.id === id)?.name || ''
  change()
}
function suggestProjects(query: string, accept: (options: ReferenceSuggestion[]) => void) {
  accept(matchingReferences(props.projects, study.value.projectId && query === study.value.project ? '' : query, 'code'))
}
function updateProject(value: string | number) {
  const text = String(value)
  if (text === study.value.project) return
  if (study.value.projectId) Object.assign(study.value, { projectId: '', projectName: '', customer: '' })
  study.value.project = text
  change()
}
function selectProject(option: ReferenceSuggestion) {
  const project = props.projects?.find(item => item.id === option.id)
  if (!project) return
  Object.assign(study.value, { projectId: project.id, project: project.code, projectName: project.name, customer: project.customerName || '' })
  change()
}
function redoShape(key: keyof typeof grrMax, event: Event) {
  const input = event.target as HTMLInputElement
  const current = study.value
  const old = { parts: current.parts.length, operators: current.operators.length, trials: current.trials }
  const value = input.valueAsNumber
  if (!Number.isInteger(value) || value < 2 || value > grrMax[key]) {
    input.value = String(old[key])
    message.value = '请输入 2～' + grrMax[key] + ' 的整数。'
    return
  }
  if (value === old[key]) return
  const next = { ...old, [key]: value }
  const losesData = key === 'parts'
    ? current.parts.slice(value).some(part => part.values.some(group => group.some(reading => reading.trim())))
    : key === 'operators'
      ? current.operators.slice(value).some(Boolean) || current.parts.some(part => part.values.slice(value).some(group => group.some(reading => reading.trim())))
      : current.parts.some(part => part.values.some(group => group.slice(value).some(reading => reading.trim())))
  if (losesData && !window.confirm('缩小研究范围将移除超出范围的测量员或读数，确定继续？')) {
    input.value = String(old[key])
    return
  }
  current.parts = Array.from({ length: next.parts }, (_, index) => {
    const existing = current.parts[index]
    return existing ? {
      label: existing.label,
      values: Array.from({ length: next.operators }, (_, operator) =>
        Array.from({ length: next.trials }, (_, trial) => existing.values[operator]?.[trial] ?? '')),
    } : blankPart(index, next.operators, next.trials)
  })
  current.operators = Array.from({ length: next.operators }, (_, index) => current.operators[index] ?? '')
  current.operatorNames = Array.from({ length: next.operators }, (_, index) => current.operatorNames[index] ?? '')
  current.trials = next.trials
  change()
}
function togglePaste() {
  pasteOpen.value = !pasteOpen.value
  if (!pasteOpen.value) buffer.value = ''
}
function pasteReadings(text: string, startRow: number, startColumn: number, exact: boolean) {
  const rows = text.replace(/\r?\n$/, '').split(/\r?\n/)
    .map(line => line.split(line.includes('\t') ? '\t' : ',').map(value => value.trim()))
  const width = rows[0]?.length || 0
  if (!width || rows.length + startRow > study.value.parts.length || width + startColumn > columns.value.length
    || exact && (rows.length !== study.value.parts.length || width !== columns.value.length)
    || rows.some(row => row.length !== width || row.some(value => !validGrrReading(value)))) {
    message.value = exact ? '请粘贴完整数字表，每行一个样件，按测量员和轮次排列，不含表头。'
      : '粘贴范围超出测量表，或含空白、表头及无效数字。'
    return false
  }
  rows.forEach((row, i) => row.forEach((value, j) => {
    const { operator, trial } = columns.value[startColumn + j]!
    study.value.parts[startRow + i]!.values[operator]![trial] = value
  }))
  change()
  return true
}
function onPaste(event: ClipboardEvent, row: number, column: number) {
  const text = event.clipboardData?.getData('text/plain') || ''
  if (!/[\t\r\n,]/.test(text)) return
  event.preventDefault()
  pasteReadings(text, row, column, false)
}
function nextReading(event: KeyboardEvent) {
  const input = event.currentTarget as HTMLInputElement
  const next = input.closest('td')?.nextElementSibling?.querySelector<HTMLInputElement>('input[data-reading]')
    ?? input.closest('tr')?.nextElementSibling?.querySelector<HTMLInputElement>('input[data-reading]')
  focusReading(next)
}
function focusReading(input: HTMLInputElement | null | undefined) {
  if (!input) return
  input.focus()
  input.select()
}
function tabReading(event: KeyboardEvent, row: number, column: number) {
  if (event.altKey || event.ctrlKey || event.metaKey) return
  const rowCount = study.value.parts.length
  const next = column * rowCount + row + (event.shiftKey ? -1 : 1)
  if (next < 0 || next >= totalReadings.value) return
  const rows = (event.currentTarget as HTMLInputElement).closest('tbody')?.rows
  const cell = rows?.[next % rowCount]?.cells[Math.floor(next / rowCount) + 1]
  const input = cell?.querySelector<HTMLInputElement>('input[data-reading]')
  if (!input) return
  event.preventDefault()
  focusReading(input)
}
function reset() {
  if (dirty.value && !window.confirm('当前修改尚未保存，确定清空并新建分析？')) return
  study.value = newGrrStudy()
  setAuthor()
  saved.value = undefined
  dirty.value = false
  message.value = ''
  tab.value = 'input'
  pasteOpen.value = false
  buffer.value = ''
}
function clearReadings() {
  if (!window.confirm('确定清空当前测量读数？')) return
  for (const part of study.value.parts) for (const group of part.values) group.fill('')
  change()
}
async function perform(action: (signal: AbortSignal) => Promise<void>, failure: string) {
  if (busy.value) return
  const controller = requests.action = new AbortController()
  busy.value = true
  message.value = ''
  try { await action(controller.signal) }
  catch (error) {
    if (!controller.signal.aborted) message.value = error instanceof PdmApiError && /[\u3400-\u9fff]/.test(error.message) ? error.message : failure
  } finally {
    if (requests.action === controller) busy.value = false
  }
}
function save() {
  if (validation.value || saved.value) return
  const error = validateGrrReportDetails(study.value)
  if (error) {
    tab.value = 'input'
    message.value = error
    return
  }
  const snapshot = JSON.stringify(study.value)
  const id = study.value.id
  void perform(async signal => {
    const summary = await requestJson<GageSummary>(grrApi + '/records?id=' + encodeURIComponent(id),
      { method: 'POST', body: snapshot, signal }, props.token)
    if (signal.aborted || JSON.stringify(study.value) !== snapshot) return
    saved.value = summary
    study.value.tester = summary.author
    dirty.value = false
    if (summary.projectId) window.dispatchEvent(new CustomEvent(grrProjectSavedEvent, { detail: summary.projectId }))
  }, 'GRR 报告保存失败，请检查网络和当前公司权限后重试。')
}
function openRecord(id: string) {
  if (dirty.value && !window.confirm('当前修改尚未保存，确定打开历史记录？')) return
  void perform(async signal => {
    const record = await requestJson<SavedGrr>(grrApi + '/records/' + encodeURIComponent(id), { signal, cache: 'no-store' }, props.token)
    if (signal.aborted) return
    const parsed = JSON.parse(record.content) as Study
    if (record.summary.id !== id || parsed.id !== id || parsed.revision !== 1) throw new Error()
    study.value = parsed
    saved.value = record.summary
    dirty.value = false
    tab.value = 'report'
  }, '无法读取该 GRR 报告，请检查权限或刷新重试。')
}
function print() {
  if (!props.active || validation.value) return
  void perform(async signal => {
    const token = props.token
    printing.value = true
    try {
      await nextTick()
      if (signal.aborted || !props.active || !printRoot.value) return
      const { project, product, item, device, date } = study.value
      await showCalculatorPrintReport(printRoot.value, 'grr', token, { project, product, detail: item.trim() || device, date })
    } finally { printing.value = false }
  }, '无法打开 GRR 报告打印预览，请重试。')
}
</script>

<template>
  <div class="gs-root grr-study">
    <el-tabs v-model="tab" class="gs-tabs" aria-label="GRR 分析页签" :inert="busy">
      <el-tab-pane label="记录查询" name="history"/><el-tab-pane label="数据录入" name="input"/><el-tab-pane label="分析报告" name="report"/>
    </el-tabs>
    <header v-if="tab !== 'history'" class="gs-toolbar">
      <div class="gs-actions" role="group" aria-label="GRR 分析操作">
        <GageStudyDate v-model="study.date" :disabled="busy" @change="change()"/>
        <button type="button" class="pdm-secondary-action" :disabled="busy || !!validation" @click="print">导出</button>
        <button type="button" class="pdm-danger-action" :disabled="busy" @click="reset">清空</button>
        <button type="button" data-pdm-primary :disabled="busy || !!validation || !!saved" @click="save">{{ saved ? '已保存' : '保存' }}</button>
      </div>
    </header>
    <p v-if="message" role="status" class="gs-msg">{{ message }}</p>
    <GageHistory v-if="tab === 'history'" :token="token" :active="active" :route="grrApi" record-prefix="GRR" :inert="busy" @create="reset" @open="openRecord"/>
    <div v-else class="gs-body" :inert="busy && !printing">
      <div v-if="tab === 'input'" class="gs-stack gs-entry">
        <section class="gs-panel">
          <h3>产品及设备信息</h3>
          <div class="gs-fields">
            <label>项目编号 <ElAutocomplete class="gs-project-number" popper-class="gs-project-suggestions" aria-label="项目编号"
              :model-value="study.project" :fetch-suggestions="suggestProjects" :debounce="0" placeholder="选择或输入" :maxlength="120" clearable
              @update:model-value="updateProject" @select="option => selectProject(option as ReferenceSuggestion)">
              <template #default="{ item }">{{ item.code }} · {{ item.name }}</template>
            </ElAutocomplete></label>
            <label v-for="[key, label] in grrFields" :key="key">{{ label }}
              <input v-model="study[key]" :aria-label="label" maxlength="120" :readonly="!!study.projectId && (key === 'projectName' || key === 'customer')" @input="change()">
            </label>
          </div>
        </section>
        <div class="gs-layout">
          <div class="gs-stack">
            <section class="gs-panel">
              <h3>研究设置</h3>
              <div class="gs-fields grr-controls">
                <label>测试类型<el-select v-model="study.template" aria-label="测试类型" @change="applyTemplate">
                  <el-option label="通用测量" value="general"/><el-option label="气密性测试" value="leak"/>
                </el-select></label>
                <label>分析方法<el-select v-model="study.method" aria-label="分析方法" @change="change()">
                  <el-option v-for="(label, key) in methods" :key="key" :label="label" :value="key"/>
                </el-select></label>
                <label>样件数<input type="number" min="2" :max="grrMax.parts" step="1" aria-label="样件数" :value="study.parts.length" @change="redoShape('parts', $event)"></label>
                <label>测量人数<input type="number" min="2" :max="grrMax.operators" step="1" aria-label="测量人数" :value="study.operators.length" @change="redoShape('operators', $event)"></label>
                <label>重复次数<input type="number" min="2" :max="grrMax.trials" step="1" aria-label="重复次数" :value="study.trials" @change="redoShape('trials', $event)"></label>
                <label v-if="study.method === 'anova'">交互显著性水平<input v-model="study.alpha" inputmode="decimal" aria-label="交互显著性水平" @input="change()"></label>
                <label v-for="(value, index) in study.operators" :key="index">测量员 {{ index + 1 }}
                  <UserSelect :model-value="value" :aria-label="'测量员 ' + (index + 1)" placeholder="选择姓名" :loading="peoplePending" clearable
                    @update:model-value="(id: unknown) => setOperator(index, String(id || ''))">
                    <el-option v-for="person in personOptions" :key="person.id" :value="person.id" :label="person.name"
                      :disabled="person.inactive"/>
                  </UserSelect>
                </label>
              </div>
              <div v-if="peopleError" class="gs-line"><p role="alert">{{ peopleError }}</p><button type="button" class="pdm-secondary-action" @click="loadPeople">重试</button></div>
            </section>
            <section v-if="study.template === 'leak'" class="gs-panel">
              <h3>气密性测试参数</h3>
              <div class="gs-fields grr-controls">
                <template v-for="[key, label] in leakFields" :key="key">
                  <label>{{ label }}
                    <input v-model="study.leak[key]" inputmode="decimal" :aria-label="label" @input="change()">
                  </label>
                  <label v-if="key === 'pressure'">压力单位<el-select v-model="study.leak.pressureUnit" aria-label="压力单位" filterable allow-create default-first-option @change="change()">
                    <el-option v-for="unit in ['kPa','MPa','bar','Pa','psi']" :key="unit" :value="unit" :label="unit"/>
                  </el-select></label>
                </template>
              </div>
            </section>
            <section class="gs-panel">
              <h3>计算参数</h3>
              <div class="gs-fields grr-controls">
                <label>公差输入方式<el-select v-model="study.spec" aria-label="公差输入方式" @change="change()">
                  <el-option v-for="(label, key) in specifications" :key="key" :label="label" :value="key"/>
                </el-select></label>
                <label>研究变差倍数（σ）<input v-model="study.sigma" inputmode="decimal" aria-label="研究变差倍数" @input="change()"></label>
                <label v-if="study.spec === 'limits'">规格下限<input v-model="study.lower" inputmode="decimal" aria-label="规格下限" @input="change()"></label>
                <label v-if="study.spec === 'limits' || study.spec === 'upper'">规格上限<input v-model="study.upper" inputmode="decimal" aria-label="规格上限" @input="change()"></label>
                <label v-if="study.spec === 'width'">总公差<input v-model="study.width" inputmode="decimal" aria-label="总公差" @input="change()"></label>
              </div>
            </section>
            <section class="gs-panel">
              <h3>判定标准</h3>
              <div class="gs-fields grr-controls grr-rules">
                <label>选用标准<el-select v-model="study.preset" aria-label="选用标准" @change="standardChanged">
                  <el-option label="通用标准" value="standard"/><el-option label="自定义" value="custom"/>
                </el-select></label>
                <label>主判据<el-select v-model="study.rule.basis" aria-label="主判据" @change="editRule">
                  <el-option v-for="(label, key) in bases" :key="key" :label="label" :value="key"/>
                </el-select></label>
                <div v-for="[label, key, condition] in [['可接受上限', 'pass', 'passInclusive'], ['有条件接受上限', 'warn', 'warnInclusive']] as const"
                  :key="key" class="grr-limit">
                  <label :for="'grr-' + key">{{ label }}（%）</label>
                  <el-select v-model="study.rule[condition]" :aria-label="label + '比较方式'" @change="editRule">
                    <el-option v-for="inclusive in [false,true]" :key="String(inclusive)" :label="symbol(inclusive)" :value="inclusive"/>
                  </el-select>
                  <input :id="'grr-' + key" v-model="study.rule[key]" inputmode="decimal" @input="editRule">
                </div>
                <label>ndc 最低值<input v-model="study.rule.ndc" inputmode="numeric" aria-label="ndc 最低值" @input="editRule"></label>
                <label>ndc 判定方式<el-select v-model="study.rule.requireNdc" aria-label="ndc 判定方式" @change="editRule">
                  <el-option label="纳入综合判定" :value="true"/><el-option label="仅提示" :value="false"/>
                </el-select></label>
              </div>
            </section>
          </div>
          <div class="gs-stack">
            <div class="gs-metrics">
              <article v-for="(label, metric) in grrMetricLabels" :key="metric" class="pdm-stat-card">
                <span>{{ label }}</span>
                <strong class="grr-metric-value">
                  {{ !result ? '待计算' : metric === 'ndc' ? result.ndc ?? '—' : readMetric(result.primary[metric]) }}
                  <small v-if="metric === study.rule.basis" class="gs-grr-basis">主判据</small>
                </strong>
                <small v-if="metric === 'ndc' && result?.ndcLow" class="grr-ndc-warning" role="status">
                  低于设定最低值 {{ study.rule.ndc }}
                </small>
              </article>
            </div>
            <section class="gs-panel gs-measurements">
              <div class="gs-line">
                <h3>测量数据 {{ analysis.filled }} / {{ totalReadings }}</h3>
                <button type="button" class="pdm-secondary-action" @click="togglePaste">粘贴数据</button>
                <button type="button" class="pdm-danger-action" :disabled="!analysis.filled" @click="clearReadings">清空读数</button>
              </div>
              <p v-if="result" class="grr-verdict" :data-grade="result.verdict">综合判定　<span>{{ grrVerdicts[result.verdict] }}</span></p>
              <div v-if="pasteOpen" class="gs-line"><textarea v-model="buffer" aria-label="粘贴测量数据" placeholder="从 Excel 复制整块读数（不含表头）"/>
                <button type="button" data-pdm-primary @click="pasteReadings(buffer, 0, 0, true) && togglePaste()">填入</button>
              </div>
              <div class="gs-scroll">
                <table class="gs-readings grr-readings" :style="{ minWidth: (90 + columns.length * 54) + 'px' }" aria-label="GRR 测量读数">
                  <thead><tr><th rowspan="2" scope="col">样件编号</th>
                    <th v-for="(_, i) in study.operators" :key="i" :colspan="study.trials" scope="colgroup">{{ grrOperatorLabel(study, i) }}</th>
                  </tr><tr><th v-for="({ trial }, index) in columns" :key="index" scope="col">第 {{ trial + 1 }} 次</th></tr></thead>
                  <tbody><tr v-for="(part, row) in study.parts" :key="row">
                    <th scope="row"><input v-model="part.label" :aria-label="'第 ' + (row + 1) + ' 个样件编号'" maxlength="80" @input="change()"></th>
                    <td v-for="({ operator, trial }, column) in columns" :key="column">
                      <input v-model="part.values[operator]![trial]" data-reading inputmode="decimal" maxlength="40"
                        :aria-invalid="!!part.values[operator]![trial]?.trim() && !validGrrReading(part.values[operator]![trial]!)"
                        :aria-label="part.label + ' · 测量员 ' + (operator + 1) + ' · 第 ' + (trial + 1) + ' 次'"
                        @input="change()" @paste="onPaste($event, row, column)"
                        @keydown.enter.prevent="nextReading" @keydown.tab="tabReading($event, row, column)">
                    </td>
                  </tr></tbody>
                </table>
              </div>
              <p v-if="validation" class="gs-msg">{{ validation }}</p>
              <p v-else-if="result?.warning" class="gs-msg">{{ result.warning }}</p>
            </section>
          </div>
        </div>
      </div>
      <div v-if="tab === 'report' && (!result || validation)" class="gs-panel">{{ validation }}</div>
      <Teleport v-if="(tab === 'report' || printing) && result && !validation" to="body" :disabled="!printing">
        <div ref="printRoot" class="gs-report" :class="{ 'cycle-time-print print-root': printing }">
          <GrrStudyReport :study="study" :result="result" :document-number="documentNumber" :printing="printing" :saved-at="saved?.saved">
            <template v-if="!printing" #confirmation>
              <div class="gs-line">
                <span>结果确认</span>
                <label v-for="[value,label] in [['','待确认'],['同意','同意'],['不同意','不同意']]" :key="value">
                  <input v-model="study.decision" type="radio" name="grr-confirmation" :value="value" @change="change(false)">{{ label }}
                </label>
                <input v-model="study.note" placeholder="确认意见" aria-label="确认意见" maxlength="500" @input="change(false)">
              </div>
            </template>
          </GrrStudyReport>
        </div>
      </Teleport>
    </div>
  </div>
</template>

<style scoped>
.gs-root.grr-study .grr-controls { grid-template-columns: repeat(auto-fit, minmax(min(100%, 180px), 1fr)); }
.gs-root.grr-study .grr-rules { grid-template-columns: repeat(auto-fit, minmax(min(100%, 265px), 1fr)); }
.grr-controls :deep(.el-select) { min-width: 0; flex: 1; }
.grr-controls input:is([type=number],[inputmode=decimal],[inputmode=numeric]) { border-radius: 999px; }
.grr-metric-value { display: flex; justify-content: space-between; align-items: baseline; gap: 4px; }
.grr-metric-value small { white-space: nowrap; }
.grr-limit { display: grid; grid-template-columns: auto minmax(44px, 58px) minmax(34px, 1fr); align-items: center; gap: 4px; min-width: 0; }
.grr-limit label { white-space: normal; }
.grr-limit :deep(.el-select) { width: 100%; }
.gs-root .grr-readings th:first-child { width: auto; }
.grr-readings thead { position: sticky; top: 0; z-index: 1; }
.gs-root .grr-readings th { position: static; }
.gs-root .grr-readings tbody th { padding: 2px 0; }
.gs-root .grr-readings th input { --pdm-field-bg: transparent; width: 100%; height: 24px; padding: 0 2px; text-align: center; background: transparent; }
.grr-readings input[aria-invalid=true] { outline: 1px solid var(--pdm-danger); outline-offset: -1px; }
.gs-root .grr-readings td:nth-child(odd) { background: var(--pdm-surface); }
.grr-verdict[data-grade=pass] span { color: var(--pdm-green); }
.grr-verdict[data-grade=fail] span { color: var(--pdm-danger); }
.grr-verdict:is([data-grade=warn], [data-grade=ndc]) span { color: var(--pdm-orange); }
.gs-root .gs-metrics .grr-ndc-warning { color: var(--pdm-orange); }
</style>
