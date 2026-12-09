<script setup lang="ts">
import SearchField from './SearchField.vue'
import { useProjectCenterAccess } from '../projectCenterAccess'
const { write: projectWritable, download: projectDownload } = useProjectCenterAccess()
import { documentVersionSummary, documentDrawingVersion, documentPublishedVersion } from '../drawingRevision'
import { computed, onBeforeUnmount, onMounted, ref, toRef, watch } from 'vue'
import { RotateCw } from '@lucide/vue'
import { postDesktopMessage } from '../api'
import type { DocumentFilter, DocumentNode, DrawingReviewBadge, SolidWorksOpenMode, WorkspaceLocalFileState } from '../types'
import { provideDocumentTreeRowWindow } from '../documentTreeRowWindow'
import CadDocumentIcon from './CadDocumentIcon.vue'
import DocumentTreeNode from './DocumentTreeNode.vue'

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
const drawingPageSize = 80
const drawingPageCount = computed(() => Math.ceil(props.drawings.length / drawingPageSize))
const visibleDrawings = computed(() => props.drawings.slice(drawingPage.value * drawingPageSize, (drawingPage.value + 1) * drawingPageSize))
watch([() => props.drawings, query, filter], () => { drawingPage.value = 0 })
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
  <section class="pdm-panel pdm-tree-panel" data-pdm-native-scroll aria-label="项目设计树">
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
    <div class="pdm-tree-columns" aria-hidden="true"><span>名称</span><span>图纸版本 / 发布版本</span></div>
    <ul v-if="filter === 'drawing' && drawings.length" ref="drawingList" class="pdm-tree pdm-drawing-list" aria-label="2D工程图列表">
      <li v-for="drawing in visibleDrawings" :key="drawing.id">
        <button
          type="button"
          class="pdm-tree-row"
          :class="{ 'is-selected': drawing.id === selectedId, 'has-version-warning': drawing.versionAlignment === 'StructureStale' || drawing.versionAlignment === 'NotSnapshotted', 'has-version-conflict': drawing.versionAlignment === 'VersionConflict' }"
          @click="emit('select', drawing)"
          @contextmenu.prevent="showContext(drawing, $event)"
        >
          <span class="pdm-tree-row__content"><CadDocumentIcon :kind="drawing.kind" :status="drawing.status" :size="17" /><span class="pdm-tree-row__label"><strong>{{ drawing.drawingNumber }}</strong><small>{{ drawing.name }}</small></span></span>
          <span class="pdm-tree-row__version" :title="`${documentVersionSummary(drawing)}；存档版本：${drawing.version}`">
            <span class="pdm-tree-row__states">
              <small v-if="drawing.documentId && reviewStates[drawing.documentId]" class="pdm-review-badge" :class="`is-${reviewStates[drawing.documentId].tone}`" :title="reviewStates[drawing.documentId].label">{{ reviewStates[drawing.documentId].label }}</small>
              <small v-if="drawing.documentId && localStates[drawing.documentId]" class="pdm-local-state" :class="`is-${localStates[drawing.documentId].localState}`" :title="localStates[drawing.documentId].message">{{ localStates[drawing.documentId].localStateLabel }}</small>
              <small v-if="drawing.status === 'Unarchived'">未存档</small>
            </span>
            <span class="pdm-tree-row__versions">
              <em class="pdm-tree-drawing-version" :title="drawing.versionAlignment === 'StructureStale' ? '引用版本较旧，请在插件中核对引用版本。' : `图纸版本 ${documentDrawingVersion(drawing)}`">{{ documentDrawingVersion(drawing) }}</em>
              <small class="pdm-tree-published-version" :title="`发布版本 ${documentPublishedVersion(drawing)}`">{{ documentPublishedVersion(drawing) }}</small>
            </span>
          </span>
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
      <span><i class="is-green" />只读缓存</span>
      <span><i class="is-blue" />可编辑</span>
      <span><i class="is-orange" />需处理</span>
    </footer>
  </section>
</template>
