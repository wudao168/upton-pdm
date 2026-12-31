<script setup lang="ts">
import { computed, ref, shallowRef, watch } from 'vue'
import { readSupplySummary, type SupplyProjectSummary } from '../productionSupply'
import SearchField from './SearchField.vue'
import ProductionSupplyOverview from './ProductionSupplyOverview.vue'
import '../styles/production-lists.css'

const props = defineProps<{ token: string; active: boolean }>()
defineEmits<{ project: [code: string] }>()
const projects = shallowRef<SupplyProjectSummary[]>([])
const search = ref(''), secondary = ref(false), refresh = ref(0), error = ref(''), loading = ref(false)
const tabs = ['整体交付', '项目齐套率']
const visible = computed(() => projects.value.filter(p => (p.project + ' ' + p.name).toLowerCase().includes(search.value.trim().toLowerCase())))
watch(() => [props.token, props.active, refresh.value], async (_, __, invalidate) => {
  const request = new AbortController()
  invalidate(() => request.abort())
  projects.value = []
  error.value = ''
  if (!props.active || !props.token) return
  loading.value = true
  try {
    const result = await readSupplySummary(props.token, '', request.signal)
    if (!request.signal.aborted) projects.value = result
  } catch {
    if (!request.signal.aborted) error.value = '读取外协汇总失败，请检查项目跟单权限及网络后刷新。'
  } finally { if (!request.signal.aborted) loading.value = false }
}, { immediate: true })
</script>

<template>
  <section class="production-list" aria-label="外协项目交付总览" :aria-busy="loading">
    <div class="pdm-toolbar">
      <button v-for="(label, i) in tabs" :key="label" class="pdm-secondary-action" :aria-pressed="secondary === Boolean(i)" @click="secondary = Boolean(i)">{{ label }}</button>
      <SearchField><input v-model="search" type="search" aria-label="搜索外协项目" placeholder="项目号/名称"></SearchField>
      <button class="pdm-secondary-action" :disabled="loading" @click="refresh++">刷新</button>
    </div>
    <div v-if="error" role="alert">{{ error }}</div>
    <ProductionSupplyOverview v-else :projects="visible" :kit="secondary" :loading="loading"
      @project="$emit('project', $event)" />
  </section>
</template>
