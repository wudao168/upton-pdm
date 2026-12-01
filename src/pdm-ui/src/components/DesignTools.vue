<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, shallowRef, watch, type ComponentPublicInstance } from 'vue'
import { ElMessageBox } from 'element-plus'
import { requestJson } from '../api'
import { createClientUuid } from '../clientId'
import { cycleTimeHistoryLabel, readCycleTimeScheme, type CycleTimeSchemeIdentity } from '../designTools/cycleTimeHistory'
import { schemeStorageKey } from '../designTools/cycleTimeScheme'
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
type CalculatorHandle = { getSchemeSnapshot(): unknown }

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
const tabCommands = ref<{ handleOpen(): void }>()
let request: AbortController | undefined
let historyRequest: AbortController | undefined
let disposed = false

function initialTabs(): CalculatorTab[] {
  return [{ id: calculatorHome, title: '', fallbackTitle: '节拍计算器', copied: false }]
}

function boundedTitle(value: unknown) {
  return typeof value === 'string' ? value.trim().slice(0, titleLimit) : ''
}

function restoreTabs(scope: string) {
  const tabs = initialTabs()
  let selected = calculatorHome
  try {
    const raw = localStorage.getItem(schemeStorageKey(scope, tabStorageSuffix))
    if (raw) {
      const stored = JSON.parse(raw)
      tabs[0].customTitle = boundedTitle(stored?.primaryTitle)
      const entryIds = new Set([calculatorHome, historyPane])
      if (Array.isArray(stored?.tabs)) {
        for (const tab of stored.tabs) {
          if (typeof tab?.id !== 'string' || !/^calculator-[a-f0-9-]+$/.test(tab.id) || entryIds.has(tab.id)) continue
          entryIds.add(tab.id)
          tabs.push({
            id: tab.id,
            title: boundedTitle(tab.title),
            customTitle: boundedTitle(tab.customTitle),
            fallbackTitle: boundedTitle(tab.fallbackTitle) || `方案 ${tabs.length + 1}`,
            copied: tab.copied === true,
          })
        }
      }
      if (tabs.some(tab => tab.id === stored?.selected) || (stored?.selected === historyPane && props.canViewHistory)) selected = stored.selected
    }
  } catch { /* Tab preferences are optional. */ }
  return { tabs, selected }
}

const initialWorkspace = restoreTabs(props.scope)
const calculators = shallowRef(initialWorkspace.tabs)
const activePane = ref(initialWorkspace.selected)
const activeCalculator = computed(() => calculators.value.find(tab => tab.id === activePane.value))
const visiblePanes = computed(() => props.canViewHistory
  ? [queryTab, ...calculators.value]
  : calculators.value)

function persistTabs() {
  try {
    const tabs = calculators.value.slice(1).map(({ id, title, customTitle, fallbackTitle, copied }) => ({ id, title, customTitle, fallbackTitle, copied }))
    const primaryTitle = calculators.value[0].customTitle
    localStorage.setItem(schemeStorageKey(props.scope, tabStorageSuffix), JSON.stringify({ tabs, primaryTitle, selected: activePane.value }))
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

function setCalculatorHandle(id: string, value: Element | ComponentPublicInstance | null) {
  if (!value || !('getSchemeSnapshot' in value) || typeof value.getSchemeSnapshot !== 'function') {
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
  const id = `calculator-${createClientUuid()}`
  const occupied = new Set(calculators.value.map(tab => tab.fallbackTitle))
  let number = 2
  while (occupied.has(`方案 ${number}`)) number++
  calculators.value = [...calculators.value, { id, fallbackTitle: `方案 ${number}`, title: boundedTitle(title), copied, initialScheme, initialRecord }]
  activePane.value = id
}

function closeCalculator(value: string | number) {
  const index = calculators.value.findIndex(tab => tab.id === value)
  if (index <= 0) return
  const next = calculators.value.filter(tab => tab.id !== value)
  if (activePane.value === value) activePane.value = next[index - 1].id
  calculators.value = next
}

function handleCommand(command: string | number | object) {
  if (command === 'new') {
    addCalculator()
    return
  }
  const current = activeCalculator.value
  if (!current) return
  if (command === 'rename') {
    void renameCalculator(current)
    return
  }
  if (command !== 'copy') return
  const calculator = handles.get(current.id)
  if (calculator) addCalculator({
    initialScheme: calculator.getSchemeSnapshot(), title: current.customTitle || current.title || current.fallbackTitle, copied: true,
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
  const restored = restoreTabs(scope)
  calculators.value = restored.tabs
  activePane.value = restored.selected
})
watch([() => props.token, () => props.scope], () => {
  cancelHistoryOpen()
  void authorize()
}, { immediate: true })
watch([() => props.active, () => props.canViewHistory, activePane], ([active, canViewHistory, pane]) => {
  if (!canViewHistory && pane === historyPane) activePane.value = calculatorHome
  if (!active || !canViewHistory || pane !== historyPane) cancelHistoryOpen()
})
watch([calculators, activePane], persistTabs)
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
          addable
          @tab-add="tabCommands?.handleOpen()"
          @tab-remove="closeCalculator"
        >
          <template #add-icon>
            <el-dropdown ref="tabCommands" trigger="click" placement="bottom-start" @command="handleCommand">
              <button
                type="button"
                class="design-tools__add"
                aria-label="添加节拍计算页签"
                aria-haspopup="menu"
                title="添加节拍计算页签"
                @click.stop
                @keydown.stop
              >＋</button>
              <template #dropdown>
                <el-dropdown-menu>
                  <el-dropdown-item command="new">新建</el-dropdown-item>
                  <el-dropdown-item command="copy" :disabled="!activeCalculator">复制当前方案</el-dropdown-item>
                  <el-dropdown-item command="rename" :disabled="!activeCalculator || renaming">重命名当前页签</el-dropdown-item>
                </el-dropdown-menu>
              </template>
            </el-dropdown>
          </template>
          <el-tab-pane
            v-for="tab in visiblePanes"
            :key="tab.id"
            :label="'history' in tab ? cycleTimeHistoryLabel : calculatorTitle(tab)"
            :name="tab.id"
            :closable="tab.id !== calculatorHome && tab.id !== historyPane"
            lazy
          >
            <template v-if="!('history' in tab)" #label>
              <span :title="`双击重命名：${calculatorTitle(tab)}`" @dblclick.stop="renameCalculator(tab)">{{ calculatorTitle(tab) }}</span>
            </template>
            <div v-if="'history' in tab" class="design-tools__history">
              <p v-if="historyOpening || historyError" class="design-tools__notice" :role="historyError ? 'alert' : 'status'">
                {{ historyError || '正在打开方案…' }}
              </p>
              <CycleTimeSchemeHistory
                :token="token" :active="active && selectedTab === 'cycle-time' && activePane === historyPane"
                :revision="historyRevision" :can-edit="!!canSave" :can-delete="!!canDelete" @open="openHistoryScheme"
              />
            </div>
            <CycleTimeCalculator
              v-else
              :ref="value => setCalculatorHandle(tab.id, value)"
              :token="token" :scope="calculatorScope(tab.id)" :author="author" :projects="projects" :customers="customers"
              :company-name="companyName"
              :can-save="canSave" :initial-scheme="tab.initialScheme" :initial-record="tab.initialRecord" :id-suffix="tab.id === calculatorHome ? '' : tab.id"
              :active="active && selectedTab === 'cycle-time' && activePane === tab.id"
              @saved="historyRevision++" @title-change="title => updateCalculatorTitle(tab.id, title)"
            />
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
.design-tools__panes > :deep(.el-tabs__header) { display:flex; align-items:center; justify-content:flex-start; gap:4px; }
.design-tools__panes > :deep(.el-tabs__header > .el-tabs__nav-wrap) { flex:0 1 auto; min-width:0; }
.design-tools__panes > :deep(.el-tabs__header > .el-tabs__new-tab) { display:contents; }
.design-tools__panes > :deep(.el-tabs__header > .el-tabs__new-tab > .el-dropdown) { flex:none; }
.design-tools__add { display:grid; place-items:center; width:28px; height:28px; padding:0; border:1px solid var(--pdm-container-border,var(--pdm-border)); border-radius:999px; background:var(--pdm-surface); color:var(--pdm-text); cursor:pointer; }
.design-tools__add:hover { background:var(--pdm-surface-muted); }
.design-tools__history { display:flex; flex:1; flex-direction:column; min-height:0; min-width:0; }
.design-tools__notice { margin:8px 0 0; color:var(--pdm-muted); }
.design-tools__notice[role="alert"] { color:var(--pdm-danger); }
.design-tools__status { display:flex; align-items:center; gap:12px; margin:auto; }
</style>
