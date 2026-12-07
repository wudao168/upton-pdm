<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, shallowRef, watch, type ComponentPublicInstance } from 'vue'
import { ElMessageBox } from 'element-plus'
import { requestJson } from '../api'
import { createClientUuid } from '../clientId'
import { cycleTimeHistoryLabel, readCycleTimeScheme, type CycleTimeSchemeIdentity } from '../designTools/cycleTimeHistory'
import { DRAFT_SUFFIX, schemeStorageKey } from '../designTools/cycleTimeScheme'
import type { PdmCustomer, ProjectSummary } from '../types'
import { userErrorMessage } from '../userErrorMessage'
import CycleTimeCalculator from './CycleTimeCalculator.vue'
import CycleTimeSchemeHistory from './CycleTimeSchemeHistory.vue'

const props = defineProps<{
  token: string
  scope: string
  author: string
  active: boolean
  canViewHistory?: boolean
  canSave?: boolean
  canDelete?: boolean
  companyName?: string
  projects?: readonly ProjectSummary[]
  customers?: readonly PdmCustomer[]
}>()
type CalculatorTab = {
  id: string; title: string; customTitle?: string; fallbackTitle: string; copied: boolean
  initialScheme?: unknown; initialRecord?: CycleTimeSchemeIdentity
}
type CalculatorHandle = { getSchemeSnapshot(): unknown; isSaving(): boolean }

const calculatorHome = 'calculator-home'
const historyPane = 'scheme-history'
const queryTab = { id: historyPane, history: true }
const tabStorageSuffix = 'tabs.v1'
const titleLimit = 72
const historyRevision = ref(0)
const permitted = ref(false)
const error = ref('')
const selectedTab = ref('cycle-time')
const historyOpening = ref(false)
const historyError = ref('')
const handles = new Map<string, CalculatorHandle>()
const renaming = ref(false)
const deleting = ref(false)
let request: AbortController | undefined
let historyRequest: AbortController | undefined
let disposed = false

function blankCalculator(id = calculatorHome): CalculatorTab {
  return { id, title: '', fallbackTitle: '方案1', copied: false }
}

function calculatorId() {
  return `calculator-${createClientUuid()}`
}

function boundedTitle(value: unknown) {
  return typeof value === 'string' ? value.trim().slice(0, titleLimit) : ''
}

function nextSchemeTitle(tabs: readonly CalculatorTab[]) {
  const occupied = new Set(tabs.flatMap(tab => tab.copied ? [calculatorTitle(tab)] : [calculatorTitle(tab), tab.fallbackTitle]))
  let number = 1
  while (occupied.has(`方案${number}`)) number++
  return `方案${number}`
}

function restoredFallbackTitle(value: unknown, tabs: readonly CalculatorTab[]) {
  const title = boundedTitle(value)
  if (!title || title === '节拍计算器') return nextSchemeTitle(tabs)
  return title.replace(/^方案 ([1-9]\d*)$/, '方案$1')
}

function restoreTabs(scope: string) {
  const tabs: CalculatorTab[] = []
  try {
    const raw = localStorage.getItem(schemeStorageKey(scope, tabStorageSuffix))
    const stored = raw ? JSON.parse(raw) : null
    if (stored?.primaryClosed !== true) tabs.push({ ...blankCalculator(), customTitle: boundedTitle(stored?.primaryTitle) })
    const entryIds = new Set([calculatorHome, historyPane])
    if (Array.isArray(stored?.tabs)) {
      for (const tab of stored.tabs) {
        if (typeof tab?.id !== 'string' || !/^calculator-[a-f0-9-]+$/.test(tab.id) || entryIds.has(tab.id)) continue
        entryIds.add(tab.id)
        tabs.push({
          id: tab.id,
          title: boundedTitle(tab.title),
          customTitle: boundedTitle(tab.customTitle),
          fallbackTitle: restoredFallbackTitle(tab.fallbackTitle, tabs),
          copied: tab.copied === true,
        })
      }
    }
    if (!tabs.length) tabs.push(blankCalculator(calculatorId()))
  } catch { if (!tabs.length) tabs.push(blankCalculator()) }
  return tabs
}

const calculators = shallowRef(restoreTabs(props.scope))
const activePane = ref(calculators.value[0].id)
const visiblePanes = computed(() => props.canViewHistory
  ? [queryTab, ...calculators.value]
  : calculators.value)

function persistTabs() {
  try {
    const tabs = calculators.value.filter(tab => tab.id !== calculatorHome)
      .map(({ id, title, customTitle, fallbackTitle, copied }) => ({ id, title, customTitle, fallbackTitle, copied }))
    const primary = calculators.value.find(tab => tab.id === calculatorHome)
    localStorage.setItem(schemeStorageKey(props.scope, tabStorageSuffix), JSON.stringify({
      tabs, primaryTitle: primary?.customTitle, primaryClosed: !primary,
    }))
  } catch { /* Local tab preferences are optional. */ }
}

function calculatorScope(id: string) {
  return id === calculatorHome ? props.scope : `${props.scope}:${id}`
}

function calculatorTitle(tab: CalculatorTab) {
  if (tab.customTitle) return tab.customTitle
  const title = tab.title || tab.fallbackTitle
  return tab.copied ? `${title} · 副本` : title
}

function updateCalculatorTitle(id: string, title: string) {
  if (id === calculatorHome) return
  const tab = calculators.value.find(entry => entry.id === id)
  if (!tab || tab.customTitle) return
  const name = boundedTitle(title)
  if (tab.title === name) return
  calculators.value = calculators.value.map(tab => tab.id === id ? { ...tab, title: name } : tab)
}

async function renameCalculator(tab: CalculatorTab) {
  if (renaming.value) return
  const scope = props.scope
  renaming.value = true
  try {
    const result = await ElMessageBox.prompt('输入新的页签名称。', '重命名页签', {
      inputValue: calculatorTitle(tab),
      inputValidator: value => !value?.trim() ? '请输入页签名称。'
        : value.trim().length > titleLimit ? `页签名称最多 ${titleLimit} 个字符。` : true,
      confirmButtonText: '保存',
      cancelButtonText: '取消',
    })
    if (disposed || props.scope !== scope) return
    const name = boundedTitle(result.value)
    if (!name) return
    calculators.value = calculators.value.map(entry => entry.id === tab.id ? { ...entry, customTitle: name } : entry)
  } catch { /* Closing the rename prompt leaves the current title intact. */ }
  finally { renaming.value = false }
}

function requestTabRename(event: Event) {
  const target = event.target instanceof Element ? event.target.closest('[role="tab"]') : null
  const id = target?.querySelector<HTMLElement>('[data-cycle-calculator-tab]')?.dataset.cycleCalculatorTab
  const tab = calculators.value.find(entry => entry.id === id)
  if (!tab) return
  event.preventDefault()
  event.stopPropagation()
  void renameCalculator(tab)
}

function setCalculatorHandle(id: string, value: Element | ComponentPublicInstance | null) {
  if (!value || !('getSchemeSnapshot' in value) || typeof value.getSchemeSnapshot !== 'function'
    || !('isSaving' in value) || typeof value.isSaving !== 'function') {
    handles.delete(id)
    return
  }
  handles.set(id, value as CalculatorHandle)
  const bootstrap = calculators.value.find(tab => tab.id === id)?.initialScheme
  if (bootstrap === undefined) return
  // The mounted calculator has initialized its draft. Release its bootstrap copy.
  void nextTick(() => {
    if (!calculators.value.some(tab => tab.id === id && tab.initialScheme === bootstrap)) return
    calculators.value = calculators.value.map(tab => tab.id === id ? { ...tab, initialScheme: undefined, initialRecord: undefined } : tab)
  })
}

function addCalculator({ initialScheme, initialRecord, title = '', copied = false }: Partial<CalculatorTab> = {}) {
  const id = calculatorId()
  const name = boundedTitle(title)
  const fallbackTitle = ((copied || initialRecord) && name) || nextSchemeTitle(calculators.value)
  calculators.value = [...calculators.value, { id, fallbackTitle, title: name, copied, initialScheme, initialRecord }]
  activePane.value = id
}

function deleteDisabled(id: string) {
  return deleting.value || handles.get(id)?.isSaving() === true
}

async function deleteCalculator(tab: CalculatorTab) {
  if (deleteDisabled(tab.id)) return
  const scope = props.scope
  deleting.value = true
  try {
    await ElMessageBox.confirm(`删除「${calculatorTitle(tab)}」页签及其本机草稿？已保存的方案仍可在记录查询中打开。`, '删除页签', {
      type: 'warning', confirmButtonText: '删除', cancelButtonText: '取消', confirmButtonClass: 'pdm-danger-confirm',
    })
    const index = calculators.value.findIndex(entry => entry.id === tab.id)
    if (disposed || props.scope !== scope || index < 0 || handles.get(tab.id)?.isSaving()) return
    const next = calculators.value.filter(entry => entry.id !== tab.id)
    if (!next.length) next.push(blankCalculator(calculatorId()))
    calculators.value = next
    if (activePane.value === tab.id) activePane.value = next[Math.max(0, index - 1)].id
    try { localStorage.removeItem(schemeStorageKey(calculatorScope(tab.id), DRAFT_SUFFIX)) }
    catch { /* Draft storage is optional. */ }
  } catch { /* Closing the confirmation leaves the tab intact. */ }
  finally { deleting.value = false }
}

function copyCalculator(tab: CalculatorTab) {
  const calculator = handles.get(tab.id)
  if (calculator) addCalculator({
    initialScheme: calculator.getSchemeSnapshot(), title: tab.customTitle || tab.title || tab.fallbackTitle, copied: true,
  })
}

function cancelHistoryOpen() {
  historyRequest?.abort()
  historyRequest = undefined
  historyOpening.value = false
  historyError.value = ''
}

async function openHistoryScheme(id: string) {
  if (!props.canViewHistory) return
  cancelHistoryOpen()
  const controller = new AbortController()
  historyRequest = controller
  historyOpening.value = true
  try {
    const snapshot = await readCycleTimeScheme(props.token, id, controller.signal)
    if (!controller.signal.aborted) addCalculator({
      initialScheme: snapshot.scheme,
      initialRecord: { id: snapshot.id, savedAt: snapshot.savedAt, canUpdate: snapshot.canUpdate },
      title: snapshot.projectName || snapshot.projectNumber || '已保存方案',
    })
  } catch (reason) {
    if (!controller.signal.aborted) historyError.value = reason instanceof Error ? userErrorMessage(reason.message) : '打开节拍方案失败，请重试。'
  } finally {
    if (!controller.signal.aborted) {
      historyOpening.value = false
      historyRequest = undefined
    }
  }
}

async function authorize() {
  request?.abort()
  const controller = new AbortController()
  request = controller
  error.value = ''
  permitted.value = false
  try {
    await requestJson<void>('/api/design-tools/cycle-time', { signal: controller.signal }, props.token, 15000, '节拍计算加载超时，请重试。')
    if (!controller.signal.aborted) permitted.value = true
  } catch (cause) {
    if (!controller.signal.aborted) error.value = cause instanceof Error ? userErrorMessage(cause.message) : '节拍计算加载失败，请重试。'
  }
}

watch(() => props.scope, scope => {
  cancelHistoryOpen()
  handles.clear()
  historyRevision.value = 0
  calculators.value = restoreTabs(scope)
  activePane.value = calculators.value[0].id
})
watch([() => props.token, () => props.scope], () => {
  cancelHistoryOpen()
  void authorize()
}, { immediate: true })
watch([() => props.active, () => props.canViewHistory, activePane], ([active, canViewHistory, pane], [wasActive]) => {
  if ((active && !wasActive) || (!canViewHistory && pane === historyPane)) activePane.value = calculators.value[0].id
  if (!active || !canViewHistory || pane !== historyPane) cancelHistoryOpen()
})
watch(calculators, persistTabs)
onBeforeUnmount(() => {
  disposed = true
  request?.abort()
  cancelHistoryOpen()
})
</script>

<template>
  <el-tabs v-model="selectedTab" class="design-tools" aria-label="设计工具">
    <el-tab-pane label="节拍计算" name="cycle-time">
      <div v-if="permitted" :key="scope" class="design-tools__workspace">
        <el-tabs
          v-model="activePane"
          class="design-tools__panes"
          aria-label="节拍方案页签"
          @dblclick="requestTabRename"
          @contextmenu="requestTabRename"
          @keydown.f2="requestTabRename"
        >
          <el-tab-pane
            v-for="tab in visiblePanes"
            :key="tab.id"
            :label="'history' in tab ? cycleTimeHistoryLabel : calculatorTitle(tab)"
            :name="tab.id"
            lazy
          >
            <template v-if="!('history' in tab)" #label>
              <span :data-cycle-calculator-tab="tab.id" title="双击、右键或按 F2 重命名">{{ calculatorTitle(tab) }}</span>
            </template>
            <div v-if="'history' in tab" class="design-tools__history">
              <p v-if="historyOpening || historyError" class="design-tools__notice" :role="historyError ? 'alert' : 'status'">
                {{ historyError || '正在打开方案…' }}
              </p>
              <CycleTimeSchemeHistory
                :token="token" :active="active && selectedTab === 'cycle-time' && activePane === historyPane"
                :revision="historyRevision" :can-edit="!!canSave" :can-delete="!!canDelete" @open="openHistoryScheme"
              >
                <template #toolbar-start>
                  <button type="button" data-pdm-primary @click="addCalculator()">新建</button>
                </template>
              </CycleTimeSchemeHistory>
            </div>
            <CycleTimeCalculator
              v-else
              :ref="value => setCalculatorHandle(tab.id, value)"
              :token="token" :scope="calculatorScope(tab.id)" :author="author" :projects="projects" :customers="customers"
              :company-name="companyName"
              :can-save="canSave" :initial-scheme="tab.initialScheme" :initial-record="tab.initialRecord" :id-suffix="tab.id === calculatorHome ? '' : tab.id"
              :active="active && selectedTab === 'cycle-time' && activePane === tab.id"
              @saved="historyRevision++" @title-change="title => updateCalculatorTitle(tab.id, title)"
            >
              <template #tab-actions>
                <button type="button" data-pdm-primary @click="addCalculator()">新建</button>
                <button type="button" class="pdm-secondary-action" title="复制当前页签的参数" @click="copyCalculator(tab)">复制</button>
                <button type="button" class="pdm-danger-action" title="删除当前页签及本机草稿" :disabled="deleteDisabled(tab.id)" @click="deleteCalculator(tab)">删除</button>
              </template>
            </CycleTimeCalculator>
          </el-tab-pane>
        </el-tabs>

      </div>
      <div v-else class="design-tools__status" :role="error ? 'alert' : 'status'">
        {{ error || '正在加载节拍计算…' }}
        <button v-if="error" type="button" @click="authorize">重试</button>
      </div>
    </el-tab-pane>
  </el-tabs>
</template>

<style scoped>
.design-tools { display:flex; flex:1; flex-direction:column; min-height:0; min-width:0; }
.design-tools :deep(.el-tabs__header) { margin-bottom:0; }
.design-tools :deep(.el-tabs__content) { display:flex; flex:1; min-height:0; }
.design-tools :deep(.el-tab-pane) { display:flex; flex:1; min-height:0; min-width:0; }
.design-tools__workspace { position:relative; display:flex; flex:1; min-height:0; min-width:0; }
.design-tools__panes { display:flex; flex:1; flex-direction:column; min-height:0; min-width:0; }
.design-tools__history { display:flex; flex:1; flex-direction:column; min-height:0; min-width:0; }
.design-tools__notice { margin:8px 0 0; color:var(--pdm-muted); }
.design-tools__notice[role="alert"] { color:var(--pdm-danger); }
.design-tools__status { display:flex; align-items:center; gap:12px; margin:auto; }
</style>
