<script setup lang="ts">
import SearchField from './SearchField.vue'
import { useProjectCenterAccess } from '../projectCenterAccess'
const { write: projectWritable, download: projectDownload } = useProjectCenterAccess()
import { documentVersionSummary } from '../drawingRevision'
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, toRef, useId, watch } from 'vue'
import { RotateCw } from '@lucide/vue'
import { ElTooltip } from 'element-plus'
import { postDesktopMessage } from '../api'
import type { DocumentFilter, DocumentNode, DrawingReviewBadge, SolidWorksOpenMode, WorkspaceLocalFileState } from '../types'
import { provideDocumentTreeRowWindow } from '../documentTreeRowWindow'
import DocumentTreeNode from './DocumentTreeNode.vue'
import DocumentTreeRowDetails from './DocumentTreeRowDetails.vue'

const props = withDefaults(defineProps<{
  root?: DocumentNode
  drawings: DocumentNode[]
  selectedId: string
  allCount: number
  modelCount: number
  drawingCount: number
  warningCount: number
  canEdit?: boolean
  reviewStates?: Record<string, DrawingReviewBadge>
  localStates?: Record<string, WorkspaceLocalFileState>
  refreshing?: boolean
}>(), { canEdit: false, reviewStates: () => ({}), localStates: () => ({}), refreshing: false })

const query = defineModel<string>('query', { required: true })
const queryInput = ref(query.value)
const filter = defineModel<DocumentFilter>('filter', { required: true })
const emit = defineEmits<{ select: [node: DocumentNode]; refresh: []; open: [node: DocumentNode, mode: SolidWorksOpenMode]; openFolder: [node: DocumentNode]; versions: [node: DocumentNode] }>()
const contextNode = ref<DocumentNode>()
const contextLeft = ref(0)
const contextTop = ref(0)
const solidWorksAvailable = ref(false)
const drawingPage = ref(0)
const drawingList = ref<HTMLUListElement | null>(null)
const referenceList = ref<HTMLUListElement | null>(null)
provideDocumentTreeRowWindow(referenceList, toRef(props, 'root'))
const tooltipId = useId()
const hoveredRow = shallowRef<HTMLButtonElement>()
const focusedRow = shallowRef<HTMLButtonElement>()
const activeRow = computed(() => hoveredRow.value ?? focusedRow.value)
const rowTooltip = shallowRef<{ row: HTMLButtonElement; text: string }>()

function documentRow(target: EventTarget | null) {
  if (!(target instanceof Element)) return
  const row = target.closest<HTMLButtonElement>('.pdm-tree-row')
  if (row && (drawingList.value?.contains(row) || referenceList.value?.contains(row))) return row
}

function trackHover(event: MouseEvent) {
  hoveredRow.value = documentRow(event.type === 'mouseout' ? event.relatedTarget : event.target)
}

function trackFocus(event: FocusEvent) {
  const row = documentRow(event.type === 'focusout' ? event.relatedTarget : event.target)
  focusedRow.value = row?.matches(':focus-visible') ? row : undefined
  if (focusedRow.value) hoveredRow.value = undefined
}

function dismissRowTooltip() {
  hoveredRow.value = undefined
  focusedRow.value = undefined
}

watch([activeRow, focusedRow, () => props.root, () => props.drawings, () => props.reviewStates, () => props.localStates], ([row, focused], _, cleanup) => {
  rowTooltip.value = undefined
  if (!row?.isConnected) return
  const show = () => {
    const text = row.querySelector<HTMLElement>('[data-document-tree-detail]')?.dataset.documentTreeDetail
    if (!text || !row.isConnected) return
    rowTooltip.value = { row, text }
    row.setAttribute('aria-describedby', tooltipId)
  }
  const timer = row === focused ? undefined : window.setTimeout(show, 150)
  if (row === focused) show()
  cleanup(() => {
    window.clearTimeout(timer)
    if (row.getAttribute('aria-describedby') === tooltipId) row.removeAttribute('aria-describedby')
  })
}, { flush: 'post' })

const drawingPageSize = 80
const drawingPageCount = computed(() => Math.ceil(props.drawings.length / drawingPageSize))
const visibleDrawings = computed(() => props.drawings.slice(drawingPage.value * drawingPageSize, (drawingPage.value + 1) * drawingPageSize))
watch([() => props.drawings, query, filter], () => { drawingPage.value = 0; dismissRowTooltip() })
watch(query, value => { queryInput.value = value })

function submitSearch() {
  query.value = queryInput.value.trim()
}

function selectFilter(value: DocumentFilter) {
  if (filter.value === value) return
  filter.value = value
  queryInput.value = ''
  query.value = ''
}
function changeDrawingPage(page: number) {
  drawingPage.value = page
  dismissRowTooltip()
  if (drawingList.value) drawingList.value.scrollTop = 0
}
const filters: Array<{ value: DocumentFilter; label: string }> = [
  { value: 'all', label: '全部' },
  { value: 'model', label: '3D' },
  { value: 'drawing', label: '2D' },
  { value: 'issue', label: '异常' },
]

function showContext(node: DocumentNode, event: MouseEvent) {
  if (node.isVirtualGroup) return
  dismissRowTooltip()
  contextNode.value = node
  contextLeft.value = Math.max(8, Math.min(event.clientX, window.innerWidth - 310))
  contextTop.value = Math.max(8, Math.min(event.clientY, window.innerHeight - 340))
}

function closeContext() {
  contextNode.value = undefined
}

const contextRevision = computed(() => contextNode.value && contextNode.value.version !== '—' ? contextNode.value.version : '')

function open(mode: SolidWorksOpenMode) {
  if (!contextNode.value?.documentId || !solidWorksAvailable.value) return
  emit('open', contextNode.value, mode)
  closeContext()
}

function onCapability(event: Event) {
  solidWorksAvailable.value = Boolean((event as CustomEvent<{ available?: boolean }>).detail?.available)
}

onMounted(() => {
  window.addEventListener('click', closeContext)
  window.addEventListener('blur', closeContext)
  window.addEventListener('pdm-solidworks-capability', onCapability)
  postDesktopMessage('solidworks-capability-request')
})

onBeforeUnmount(() => {
  window.removeEventListener('click', closeContext)
  window.removeEventListener('blur', closeContext)
  window.removeEventListener('pdm-solidworks-capability', onCapability)
})
</script>

<template>
  <section class="pdm-panel pdm-tree-panel" data-pdm-native-scroll aria-label="项目设计树"
    @mouseover="trackHover" @mouseout="trackHover" @focusin="trackFocus" @focusout="trackFocus" @keydown.esc="dismissRowTooltip">
    <slot name="scope" />
    <div class="pdm-tree-search-row">
      <form class="pdm-tree-search" @submit.prevent="submitSearch">
        <SearchField>
          <input v-model="queryInput" type="search" aria-label="搜索图号或名称" placeholder="搜索图号或名称">
          <template #action><button type="submit">搜索</button></template>
        </SearchField>
      </form>
      <div class="pdm-tree-refresh">
        <button
          type="button"
          class="pdm-tree-refresh-button"
          :aria-label="refreshing ? '正在刷新设计树' : '刷新设计树'"
          :aria-busy="refreshing"
          :disabled="refreshing"
          @click="emit('refresh')"
        >
          <RotateCw class="pdm-tree-refresh-icon" :class="{ 'is-spinning': refreshing }" :size="16" aria-hidden="true" />
        </button>
      </div>
    </div>
    <div class="pdm-document-filters" role="tablist" aria-label="图档类型筛选">
      <button
        v-for="item in filters"
        :key="item.value"
        type="button"
        role="tab"
        :aria-selected="filter === item.value"
        @click="selectFilter(item.value)"
      >
        {{ item.label }}
        <small>{{ item.value === 'all' ? allCount : item.value === 'model' ? modelCount : item.value === 'drawing' ? drawingCount : warningCount }}</small>
      </button>
    </div>
    <div class="pdm-tree-columns" aria-hidden="true"><span>图号</span><span>版本</span></div>
    <ul v-if="filter === 'drawing' && drawings.length" ref="drawingList" class="pdm-tree pdm-drawing-list" aria-label="2D工程图列表">
      <li v-for="drawing in visibleDrawings" :key="drawing.id">
        <button
          type="button"
          class="pdm-tree-row"
          :class="{ 'is-selected': drawing.id === selectedId }"
          @click="emit('select', drawing)"
          @contextmenu.prevent="showContext(drawing, $event)"
        >
          <DocumentTreeRowDetails :node="drawing" :review="drawing.documentId ? reviewStates[drawing.documentId] : undefined"
            :local="drawing.documentId ? localStates[drawing.documentId] : undefined" />
        </button>
      </li>
      <li v-if="drawingPageCount > 1" class="pdm-drawing-pages">
        <button type="button" :disabled="drawingPage === 0" @click="changeDrawingPage(drawingPage - 1)">上一页</button>
        <span>第 {{ drawingPage + 1 }} / {{ drawingPageCount }} 页</span>
        <button type="button" :disabled="drawingPage + 1 >= drawingPageCount" @click="changeDrawingPage(drawingPage + 1)">下一页</button>
      </li>
    </ul>
    <ul v-else-if="filter !== 'drawing' && root" ref="referenceList" class="pdm-tree" role="tree">
      <DocumentTreeNode :node="root" :search-query="query" :selected-id="selectedId" :review-states="reviewStates" :local-states="localStates" @select="emit('select', $event)" @context="showContext" />
    </ul>
    <div v-else class="pdm-tree-empty" role="status">
      <strong>{{ allCount === 0 ? '当前项目暂无图档' : '没有匹配的图档' }}</strong>
      <span>{{ allCount === 0 ? '存档后将在这里显示设计树和工程图。' : '请调整类型筛选或搜索关键字。' }}</span>
    </div>
    <div
      v-if="contextNode"
      class="pdm-tree-context-menu"
      role="menu"
      :style="{ left: `${contextLeft}px`, top: `${contextTop}px` }"
      @click.stop
    >
      <strong>{{ contextNode.drawingNumber }} · {{ documentVersionSummary(contextNode) }}</strong>
      <button type="button" role="menuitem" :disabled="!solidWorksAvailable || !contextNode.documentId" v-if="projectDownload" @click="open('LatestReadOnly')"><span>只读打开最新受控版</span><small v-if="contextRevision">当前 {{ contextRevision }}，不占用编辑权限</small></button>
      <button type="button" role="menuitem" :disabled="!canEdit || !solidWorksAvailable || !contextNode.documentId" v-if="projectWritable" @click="open('LatestEdit')"><span>获取权限并编辑最新受控版</span><small v-if="contextRevision">将锁定当前 {{ contextRevision }}，提交后生成新工作版</small></button>
      <button type="button" role="menuitem" :disabled="!solidWorksAvailable || !contextNode.documentId" v-if="projectDownload" @click="open('LatestReleased')"><span>只读打开最近正式发布版</span><small v-if="contextRevision">最近一次正式发布基线，永久不可变</small></button>
      <button type="button" role="menuitem" :disabled="!contextNode.documentId" @click="emit('versions', contextNode); closeContext()">查看/对比历史版本…</button>
      <button type="button" role="menuitem" v-if="projectDownload" @click="emit('openFolder', contextNode); closeContext()">打开所在文件夹</button>
      <small v-if="contextNode.status === 'Virtual'">内容随父装配存档，请打开父装配查看或编辑，无需单独登记。</small>
      <small v-else-if="!contextNode.documentId">该引用尚未入库，请先在SolidWorks插件中提交整套存档</small>
      <small v-if="!solidWorksAvailable">当前电脑未安装SolidWorks或UPLM插件</small>
    </div>
    <footer class="pdm-tree-legend">
      <span><i class="pdm-tree-row__marker is-warning" aria-hidden="true">!</i>需处理</span>
      <span><i class="pdm-tree-row__marker is-danger" aria-hidden="true">×</i>异常</span>
    </footer>
    <ElTooltip v-if="rowTooltip" virtual-triggering :virtual-ref="rowTooltip.row" :visible="true"
      :enterable="false" :persistent="false" transition="" placement="right" popper-class="pdm-tree-tooltip">
      <template #content><span :id="tooltipId">{{ rowTooltip.text }}</span></template>
    </ElTooltip>
  </section>
</template>
