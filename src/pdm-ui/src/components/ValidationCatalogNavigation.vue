<script setup lang="ts">
import { ChevronRight } from '@lucide/vue'
import { computed, ref, useId, watch } from 'vue'
import type { ValidationCheckCategory, ValidationCheckGroup } from '../types'

const props = defineProps<{
  groups: ValidationCheckGroup[]
  categories: ValidationCheckCategory[]
  selectedId: string
  query?: string
  manage?: boolean
  loading?: boolean
  availableCounts?: ReadonlyMap<string, number>
}>()
const emit = defineEmits<{ select: [id: string]; editGroup: [group: ValidationCheckGroup] }>()

const navigationId = useId()
const expansion = ref(new Map<string, boolean>())
const searchExpansion = ref(new Map<string, boolean>())
const query = computed(() => props.query?.trim().toLocaleLowerCase() ?? '')
const currentExpansion = computed(() => query.value ? searchExpansion.value : expansion.value)
const ungroupedName = '未归类'

const branches = computed(() => {
  const categoriesByGroup = new Map(props.groups.map(group => [group.id, [] as ValidationCheckCategory[]]))
  const ungrouped: ValidationCheckCategory[] = []
  for (const category of props.categories) {
    const children = categoriesByGroup.get(category.groupId ?? '') ?? ungrouped
    children.push(category)
  }

  const matches = (name: string) => name.toLocaleLowerCase().includes(query.value)
  const branches = [...props.groups.map(group => ({ group, id: group.id, name: group.name, children: categoriesByGroup.get(group.id)! })),
    { group: null, id: '', name: ungroupedName, children: ungrouped }]
  return branches.flatMap(branch => {
    if (!branch.children.length && (!props.manage || !branch.group)) return []
    if (!query.value || matches(branch.name)) return [branch]
    const children = branch.children.filter(category => matches(category.name))
    return children.length ? [{ ...branch, children }] : []
  })
})

watch(query, () => searchExpansion.value.clear())
watch(() => {
  const category = props.categories.find(category => category.id === props.selectedId)
  if (!category) return undefined
  return props.groups.find(group => group.id === category.groupId)?.id ?? ''
}, id => {
  if (id == null) return
  expansion.value.set(id, true)
  searchExpansion.value.set(id, true)
})

function groupExpanded(branch: { id: string; children: ValidationCheckCategory[] }) {
  return currentExpansion.value.get(branch.id) ?? Boolean(branch.children.length)
}

function toggleGroup(branch: { id: string; children: ValidationCheckCategory[] }) {
  currentExpansion.value.set(branch.id, !groupExpanded(branch))
}
</script>

<template>
  <nav :aria-label="manage ? '检查项分类' : '可加入计划的检查分类'" class="validation-catalog__navigation">
    <div v-for="branch in branches" :key="branch.id" class="validation-catalog__branch">
      <div class="validation-catalog__group-line">
        <button type="button" class="validation-catalog__group" :aria-expanded="groupExpanded(branch)"
          :aria-controls="`${navigationId}-${branch.id || 'ungrouped'}`" @click="toggleGroup(branch)">
          <ChevronRight :size="14" aria-hidden="true" />
          <span :title="branch.name">{{ branch.name }}</span>
        </button>
        <button v-if="manage && branch.group" type="button" class="pdm-text-action validation-catalog__group-edit"
          :aria-label="`编辑一级分类：${branch.name}`" title="编辑一级分类" @click="emit('editGroup', branch.group)">
          编辑
        </button>
      </div>
      <div v-show="groupExpanded(branch)" :id="`${navigationId}-${branch.id || 'ungrouped'}`">
        <button v-for="category in branch.children" :key="category.id" type="button" class="validation-catalog__category"
          :class="{ 'is-active': selectedId === category.id, 'is-disabled': !category.isActive, 'is-complete': availableCounts && !availableCounts.get(category.id) }"
          :aria-pressed="selectedId === category.id" @click="emit('select', category.id)">
          <span :title="category.name">{{ category.name }}</span>
          <small>{{ availableCounts ? availableCounts.get(category.id) ?? 0 : `${category.itemCount}项` }}</small>
        </button>
        <p v-if="!branch.children.length" class="validation-catalog__category-empty">暂无下级分类。</p>
      </div>
    </div>
    <p v-if="!loading && !branches.length" class="validation-catalog__category-empty" role="status">{{ query ? '没有符合条件的分类。' : '暂无分类。' }}</p>
  </nav>
</template>

<style scoped>
.validation-catalog__group-line { position:relative; display:grid; }
.validation-catalog__navigation button.validation-catalog__category,
.validation-catalog__navigation button.validation-catalog__group {
  display:grid;
  grid-template-columns:minmax(0, 1fr) auto;
  align-items:center;
  height:30px;
  width:100%;
  gap:8px;
  padding:0 8px;
  box-sizing:border-box;
  border:0;
  border-radius:5px;
  color:var(--pdm-text);
  background:transparent;
  text-align:left;
  cursor:pointer;
}
.validation-catalog__navigation button.validation-catalog__group { grid-template-columns:auto minmax(0, 1fr); font-weight:600; }
.validation-catalog__group-line:has(.validation-catalog__group-edit) .validation-catalog__group { padding-right:36px; }
.validation-catalog__navigation button.validation-catalog__category { padding-left:30px; }
.validation-catalog__group[aria-expanded="true"] svg { transform:rotate(90deg); }
.validation-catalog__group-edit { position:absolute; top:3px; right:3px; display:grid; place-items:center; width:28px; height:24px; padding:0; }
.validation-catalog__category>span,.validation-catalog__group>span { overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
.validation-catalog__category>small { text-align:right; white-space:nowrap; font-variant-numeric:tabular-nums; }
.validation-catalog__category.is-disabled,.validation-catalog__category.is-complete:not(.is-active) { color:var(--pdm-muted); opacity:.68; }
.validation-catalog__navigation button.validation-catalog__category:hover,
.validation-catalog__navigation button.validation-catalog__group:hover { background:var(--pdm-theme-accent-soft); }
.validation-catalog__navigation button.validation-catalog__category.is-active { background:var(--pdm-selection-bg); }
.validation-catalog__navigation button:focus-visible { outline:2px solid var(--pdm-theme-accent); outline-offset:-2px; }
.validation-catalog__category-empty { margin:8px; color:var(--pdm-muted); }
</style>
