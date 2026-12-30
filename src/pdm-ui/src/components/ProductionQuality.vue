<script setup lang="ts">
import { computed, ref, shallowRef, watch } from 'vue'
import { ElDrawer } from 'element-plus'
import { readQuality, type QualityLot } from '../productionSupply'
import { u9UnitName } from '../u9Units'
import SearchField from './SearchField.vue'
import ProductionLotAction from './ProductionLotAction.vue'
import '../styles/production-lists.css'

const props = defineProps<{ token: string; username: string; active: boolean }>()
const rows = shallowRef<QualityLot[]>([]), selected = shallowRef<QualityLot>()
const source = ref(''), search = ref(''), stage = ref('待办理'), refresh = ref(0)
const loading = ref(false), error = ref(''), open = ref(false), receiving = ref(false)
const visible = computed(() => rows.value.filter(r => (!source.value || r.route === source.value)
  && [r.project, r.package, r.drawing, r.name, r.supplier, r.lotId].join(' ').toLowerCase().includes(search.value.trim().toLowerCase())
  && (stage.value === '全部' || (stage.value !== '待检验' && r.toReceive > 0) || (stage.value !== '待收货' && r.toInspect > 0))))
watch(() => [props.active, props.token, props.username], () => { open.value = false; selected.value = undefined })
watch(() => [props.active, props.token, props.username, refresh.value], async (_, __, invalidate) => {
  const request = new AbortController()
  invalidate(() => request.abort())
  rows.value = []
  if (!props.active || !props.token) return
  loading.value = true
  error.value = ''
  try {
    const result = await readQuality(props.token, request.signal)
    if (!request.signal.aborted) rows.value = result
  } catch {
    if (!request.signal.aborted) error.value = '质量队列读取失败，请核对检验权限及网络后刷新。'
  } finally { if (!request.signal.aborted) loading.value = false }
}, { immediate: true })
function handle(row: QualityLot, receipt: boolean) {
  selected.value = row
  receiving.value = receipt
  open.value = true
}
</script>

<template>
  <section class="production-list" aria-label="共用质量收检队列" :aria-busy="loading">
    <div class="pdm-toolbar">
      <SearchField><input v-model="search" type="search" aria-label="搜索项目、发布包、批次或图号" placeholder="项目/图号/批次"></SearchField>
      <select v-model="source" aria-label="生产来源"><option value="">全部来源</option><option value="Self">自制</option><option value="External">外协</option></select>
      <select v-model="stage" aria-label="收检状态"><option v-for="key in ['待办理','待收货','待检验','全部']" :key="key">{{ key }}</option></select>
      <button class="pdm-secondary-action" :disabled="loading" @click="refresh++">刷新</button>
      <span>共 {{ visible.length }} 批，办理时按岗位和工位核对可用数量。</span>
    </div>
    <p v-if="error" role="alert">{{ error }}</p>
    <div class="production-list__grid">
      <table><thead><tr><th>来源</th><th>项目 / 发布包</th><th>图号 / 版次</th><th>物料名称</th><th>批次</th><th>单位</th>
        <th>待收货</th><th>已收货</th><th>待检验</th><th>已合格</th><th>状态</th><th>操作</th></tr></thead>
        <tbody><tr v-for="r in visible" :key="r.lotId">
          <td>{{ r.route === 'Self' ? '自制' : '外协' }}<small v-if="r.route === 'External'">{{ r.supplier }}</small></td>
          <td>{{ r.project }}<small>{{ r.package }}</small></td><td>{{ r.drawing }}<small>{{ r.revision }}</small></td><td>{{ r.name }}</td>
          <td :title="r.lotId">{{ r.lotId.slice(0, 8) }}</td><td>{{ u9UnitName(r.unit) }}</td>
          <td>{{ r.toReceive }}</td><td>{{ r.received }}</td><td>{{ r.toInspect }}</td><td>{{ r.qualified }}</td><td>{{ r.stage }}</td>
          <td><div class="production-list__actions">
            <button v-if="r.toReceive" @click="handle(r, true)">质量收货</button>
            <button v-if="r.toInspect" @click="handle(r, false)">检验</button>
            <span v-if="!r.toReceive && !r.toInspect">—</span>
          </div></td>
        </tr></tbody>
      </table>
      <p v-if="!visible.length && !error" class="pdm-empty-info">{{ loading ? '正在读取质量批次…' : '暂无符合条件的收检批次' }}</p>
    </div>
    <el-drawer v-model="open" append-to-body destroy-on-close :close-on-click-modal="false" size="min(540px, 100vw)" :title="receiving ? '质量收货' : '质量检验'">
      <template v-if="selected">
        <p>{{ selected.project }} · {{ selected.package }} · {{ selected.drawing }} {{ selected.revision }} · {{ selected.name }}</p>
        <p>{{ selected.route === 'Self' ? '自制' : '外协' }} · {{ selected.lotId }}</p>
        <ProductionLotAction :token="token" :username="username" :release-id="selected.releaseId" :lot-id="selected.lotId"
          :kinds="receiving ? ['QualityReceived'] : ['Pass', 'Rework', 'Scrap']" @updated="refresh++" />
      </template>
    </el-drawer>
  </section>
</template>
