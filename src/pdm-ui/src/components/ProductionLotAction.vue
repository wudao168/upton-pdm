<script setup lang="ts">
import { ref, shallowRef, watch } from 'vue'
import { readProductionTrackingRelease } from '../api'
import type { ProductionReleaseRecord } from '../productionTracking'
import ProductionOperationPanel from './ProductionOperationPanel.vue'

const props = defineProps<{ token: string; username: string; releaseId: string; lotId: string; kinds: string[]; reinspection?: boolean }>()
const emit = defineEmits<{ updated: [refresh?: { reason?: string }] }>()
const record = shallowRef<ProductionReleaseRecord>()
const error = ref(''), lineId = ref('')
watch(() => [props.token, props.releaseId, props.lotId], async (_, __, invalidate) => {
  let stale = false
  invalidate(() => { stale = true })
  record.value = undefined
  error.value = ''
  try {
    const data = await readProductionTrackingRelease(props.releaseId, props.token)
    if (stale) return
    const lot = data.state.lots.find(item => item.id === props.lotId)
    if (!lot) { error.value = '批次已变化，请刷新后重新选择。'; return }
    lineId.value = lot.lineId
    record.value = data
  } catch {
    if (!stale) error.value = '暂时无法读取该批次，请核对项目内容权限及网络连接。'
  }
}, { immediate: true })
function update(data: ProductionReleaseRecord, refresh?: { reason?: string }) {
  record.value = data
  emit('updated', refresh)
}
</script>

<template>
  <ProductionOperationPanel v-if="record" :token="token" :username="username" :record="record" :line-id="lineId"
    :preferred-lot-id="lotId" :allowed-kinds="kinds" :reinspection="reinspection" @updated="update" />
  <p v-else-if="error" role="alert">{{ error }}</p>
  <p v-else role="status">正在读取批次…</p>
</template>
