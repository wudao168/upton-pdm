<script setup lang="ts">
import { computed, inject, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ChevronDown, ChevronRight, Minus } from '@lucide/vue'
import type { DocumentNode, DrawingReviewBadge, WorkspaceLocalFileState } from '../types'
import DocumentTreeRowDetails from './DocumentTreeRowDetails.vue'
import { documentThumbnail, documentThumbnailKey, requestDocumentThumbnail } from '../documentThumbnails'
import { documentTreeRowWindow } from '../documentTreeRowWindow'

const props = defineProps<{
  node: DocumentNode
  level?: number
  searchQuery?: string
  selectedId: string
  reviewStates?: Record<string, DrawingReviewBadge>
  localStates?: Record<string, WorkspaceLocalFileState>
}>()

const emit = defineEmits<{ select: [node: DocumentNode]; context: [node: DocumentNode, event: MouseEvent] }>()
const rowWindow = inject(documentTreeRowWindow, undefined)
const rowElement = ref<HTMLButtonElement | null>(null)
const nearViewport = ref(false)
const focused = ref(false)
const showDetails = computed(() => !rowWindow?.enabled.value || nearViewport.value || focused.value)
let stopObserving: (() => void) | undefined
onMounted(() => {
  if (rowElement.value) stopObserving = rowWindow?.observe(rowElement.value, visible => { nearViewport.value = visible })
})
onBeforeUnmount(() => stopObserving?.())

const expanded = ref((props.level ?? 0) === 0)
watch([() => props.searchQuery, () => props.node], () => {
  if (props.searchQuery?.trim()) expanded.value = true
}, { immediate: true })
const hasChildren = computed(() => props.node.children.length > 0)
const reviewState = computed(() => props.node.documentId ? props.reviewStates?.[props.node.documentId] : undefined)
const localState = computed(() => props.node.documentId ? props.localStates?.[props.node.documentId] : undefined)
const thumbnailKey = computed(() => documentThumbnailKey(props.node.version, localState.value))
const thumbnail = computed(() => documentThumbnail(props.node.documentId, thumbnailKey.value))
watch(() => showDetails.value ? [props.node.documentId, thumbnailKey.value] as const : undefined, identity => {
  if (identity) requestDocumentThumbnail(identity[0], identity[1])
}, { immediate: true, flush: 'post' })

function select() {
  emit('select', props.node)
}

function openContext(event: MouseEvent) {
  emit('select', props.node)
  emit('context', props.node, event)
}
</script>

<template>
  <li class="pdm-tree-item" :style="{ '--tree-level': level ?? 0 }">
    <button
      ref="rowElement"
      type="button"
      role="treeitem"
      :aria-expanded="hasChildren ? expanded : undefined"
      class="pdm-tree-row"
      :class="{ 'is-selected': selectedId === node.id, 'is-assembly': node.kind === 'Assembly' || node.isVirtualGroup }"
      @focus="focused = true"
      @blur="focused = false"
      @click="select"
      @dblclick="hasChildren && (expanded = !expanded)"
      @contextmenu.prevent="openContext"
    >
      <DocumentTreeRowDetails :node="node" :detailed="showDetails" :review="reviewState" :local="localState">
        <template #leading>
          <span class="pdm-tree-row__toggle" aria-hidden="true" @click.stop="hasChildren && (expanded = !expanded)">
            <component :is="hasChildren ? (expanded ? ChevronDown : ChevronRight) : Minus" :size="14" />
          </span>
          <img v-if="showDetails && thumbnail" class="pdm-tree-row__thumb" :src="thumbnail" alt="" loading="lazy" />
        </template>
      </DocumentTreeRowDetails>
    </button>
    <ul v-if="expanded && hasChildren" class="pdm-tree-children" role="group">
      <DocumentTreeNode
        v-for="child in node.children"
        :key="child.id"
        :node="child"
        :level="(level ?? 0) + 1"
        :search-query="searchQuery"
        :selected-id="selectedId"
        :review-states="reviewStates"
        :local-states="localStates"
        @select="emit('select', $event)"
        @context="(node, event) => emit('context', node, event)"
      />
    </ul>
  </li>
</template>
