<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { stockAlertFields, stockAlertMaterials, type StockAlertGroup } from '../stockAlertNotifications'
import type { UserNotification } from '../types'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{
  group: StockAlertGroup
  load: (day: string) => Promise<UserNotification[]>
  markRead: (day: string, through: string, materialKey?: string) => Promise<UserNotification[]>
  showStockAction?: boolean
}>()
defineEmits<{ close: []; viewStock: [] }>()

const records = ref<UserNotification[]>([])
const busy = ref(false)
const error = ref('')
let version = 0
const materials = computed(() => stockAlertMaterials(records.value).map(material => ({
  ...material, fields: stockAlertFields(material.notifications[0]), latest: material.notifications[0],
})))
const unreadCount = computed(() => materials.value.filter(material => material.unread).length)
const dateTime = new Intl.DateTimeFormat('zh-CN', { dateStyle: 'short', timeStyle: 'medium', hourCycle: 'h23', timeZone: 'Asia/Shanghai' })

async function update(mark = false, key?: string) {
  if (busy.value) return
  const through = records.value[0]?.createdAt
  if (mark && !through) return
  const day = props.group.day
  const request = ++version
  busy.value = true
  error.value = ''
  try {
    const next = mark ? await props.markRead(day, through!, key) : await props.load(day)
    if (version === request) records.value = next
  } catch (reason) {
    if (version === request) error.value = reason instanceof Error ? userErrorMessage(reason.message) : '低库存提醒读取失败，请刷新重试。'
  } finally {
    if (version === request) busy.value = false
  }
}

watch(() => props.group.day, () => {
  version++
  records.value = []
  busy.value = false
  void update()
}, { immediate: true })
watch(() => props.group.latestAt, time => {
  if (time !== records.value[0]?.createdAt) void update()
})
onBeforeUnmount(() => { version++ })
</script>

<template>
  <el-dialog :model-value="true" title="常备件低于安全库存" width="min(880px, calc(100vw - 32px))" append-to-body @close="$emit('close')">
    <div class="stock-alert-toolbar">
      <span>{{ group.day }} · {{ materials.length }} 个料号 · {{ unreadCount }} 个未读</span>
      <button type="button" class="pdm-secondary-action" :disabled="busy" @click="update()">刷新</button>
      <button type="button" class="pdm-secondary-action" :disabled="busy || !unreadCount" @click="update(true)">整组已读</button>
      <button v-if="showStockAction" type="button" class="pdm-primary-action" data-pdm-primary @click="$emit('viewStock')">查看常备件</button>
    </div>
    <p v-if="error" role="alert" class="stock-alert-error">{{ error }}</p>
    <div v-loading="busy" class="pdm-table-scroll stock-alert-detail-table">
      <table v-if="materials.length" class="pdm-project-table" data-pdm-column-layout="scroll">
        <thead><tr><th>料号</th><th>名称</th><th>现存量</th><th>安全库存</th><th>缺口</th><th>操作</th></tr></thead>
        <tbody>
          <tr v-for="material in materials" :key="material.key">
            <td>{{ material.fields?.code ?? '—' }}</td>
            <td class="stock-alert-name">
              <details>
                <summary>{{ material.fields?.name ?? material.latest.content }}</summary>
                <ul class="stock-alert-history">
                  <li v-for="record in material.notifications" :key="record.id">
                    <time :datetime="record.createdAt">{{ dateTime.format(new Date(record.createdAt)) }}</time> · {{ record.content }}
                  </li>
                </ul>
              </details>
            </td>
            <td>{{ material.fields?.stock ?? '—' }}</td>
            <td>{{ material.fields?.safety ?? '—' }}</td>
            <td>{{ material.fields?.gap ?? '—' }}</td>
            <td><button v-if="material.unread" type="button" class="pdm-text-action" :disabled="busy"
              :aria-label="`将 ${material.fields?.code ?? material.latest.title} 标为已读`" @click="update(true, material.key)">标为已读</button><span v-else>已读</span></td>
          </tr>
        </tbody>
      </table>
      <p v-else-if="!busy && !error">这一天暂无低库存提醒。</p>
    </div>
  </el-dialog>
</template>

<style scoped>
.stock-alert-toolbar { display:flex; align-items:center; gap:6px; flex-wrap:wrap; margin-bottom:10px; }
.stock-alert-toolbar span { margin-inline-end:auto; }
.stock-alert-detail-table { max-height: min(65vh, 620px); min-height:48px; overflow:auto; }
.stock-alert-detail-table table { min-width:540px; }
.stock-alert-name { text-align:start; white-space:normal; }
.stock-alert-name summary { cursor:pointer; }
.stock-alert-history { padding-inline-start:1.2em; white-space:normal; }
.stock-alert-error { color:var(--el-color-danger); }
</style>
