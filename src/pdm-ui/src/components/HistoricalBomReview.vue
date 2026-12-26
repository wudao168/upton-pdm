<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, shallowRef } from 'vue'
import { ElMessageBox } from 'element-plus'
import {
  checkHistoryBomProtection, previewHistoryBomChoice,
  type HistoryBomKind, type HistoryBomProtection, type HistoryBomRow, type HistoryBomSelection,
} from '../api'
import { historyMessage, kindLabels, kinds, type HistoryEntry } from '../historyBomWorkspace'
import { userErrorMessage } from '../userErrorMessage'

const props = defineProps<{ companyId: string; token: string; entry: HistoryEntry; initialChoices?: HistoryBomSelection['choices'] }>()
const emit = defineEmits<{
  reviewed: [row: HistoryBomRow, choices: HistoryBomSelection['choices']]
  closed: []
  updated: []
}>()
const open = ref(true)
const busy = ref(false)
const error = ref('')
const signal = new AbortController()
const result = shallowRef(props.entry.result)
const choices = ref<Partial<Record<HistoryBomKind, string>>>({ ...props.initialChoices })
const protection = shallowRef<HistoryBomProtection[]>([])
const choiceKinds = computed(() => kinds.filter(k => result.value?.candidates?.[k]?.length))
const protectionLabels = { missing: '无旧料号', conflict: '存在冲突', existing: '已有旧料号', linked: '已关联', confirmed: '已确认无旧料号' }
const canPreview = computed(() => choiceKinds.value.every(k => result.value?.candidates?.[k]?.includes(choices.value[k] || '')))

async function reviewChoices() {
  if (busy.value || !canPreview.value) return
  busy.value = true
  error.value = ''
  try {
    const selection = { projectId: props.entry.projectId, choices: { ...choices.value } }
    const [row] = await previewHistoryBomChoice(props.companyId, selection, props.token, signal.signal)
    if (signal.signal.aborted) return
    if (!row || row.projectId !== props.entry.projectId) throw new Error('未取得当前项目的核对结果，请重新核对。')
    result.value = row
    emit('reviewed', row, selection.choices)
    if (row.state !== 'conflict') open.value = false
  } catch (cause) {
    if (!signal.signal.aborted) error.value = cause instanceof Error ? userErrorMessage(cause.message) : '候选料号核对失败，请重试。'
  } finally { busy.value = false }
}

async function inspect(item?: HistoryBomProtection) {
  if (busy.value || (item && (item.state !== 'missing' || !item.stamp))) return
  busy.value = true
  error.value = ''
  try {
    if (item) {
      try {
        await ElMessageBox.confirm('请核实 U9C 中确无 ' + props.entry.projectCode + ' 的' + kindLabels[item.kind] +
          '历史料号。确认后，该类型首次正式发布时才可生成新料号。本次仅记录确认，不创建料号。', '确认无旧料号', {
          type: 'warning', confirmButtonText: '确认允许新建', cancelButtonText: '取消',
        })
      } catch { return }
      if (signal.signal.aborted) return
    }
    const rows = await checkHistoryBomProtection(props.companyId, props.entry.projectId, props.token,
      signal.signal, item ? { kind: item.kind, stamp: item.stamp! } : undefined)
    if (signal.signal.aborted) return
    protection.value = rows
    if (item) emit('updated')
  } catch (cause) {
    if (signal.signal.aborted) return
    protection.value = []
    error.value = cause instanceof Error ? userErrorMessage(cause.message) : '新建条件核对失败，请重试。'
  } finally { busy.value = false }
}
onMounted(() => { if (!choiceKinds.value.length) void inspect() })
onBeforeUnmount(() => signal.abort())
</script>

<template>
  <el-dialog v-model="open" :title="'复核历史料号 · ' + entry.projectCode" width="min(830px, 94vw)" append-to-body align-center
    :close-on-click-modal="false" :close-on-press-escape="!busy" :show-close="!busy" @closed="emit('closed')">
    <section class="history-review">
      <strong>{{ entry.name }} · {{ historyMessage(result) }}</strong>
      <el-alert v-if="error" :title="error" type="error" :closable="false" />
      <template v-if="choiceKinds.length">
        <p>请按 U9C 已核准的 A1 关系选择候选。通过核对后回到列表单独勾选，未提交的选择在关闭抽屉后清空。</p>
        <label v-for="kind in choiceKinds" :key="kind">{{ kindLabels[kind] }}
          <el-select v-model="choices[kind]" :aria-label="'选择' + kindLabels[kind] + '候选料号'" :disabled="busy" placeholder="请选择候选料号">
            <el-option v-for="code in result?.candidates?.[kind]" :key="code" :value="code" :label="code" />
          </el-select>
        </label>
      </template>
      <template v-else>
        <p>有旧料号请先同步。确认无旧料号仅放行对应类型的首次发布，不修改 U9C。</p>
        <div v-if="busy" role="status">正在复核 U9C 料号…</div>
        <table v-else-if="protection.length" data-pdm-column-layout="custom" data-pdm-min-width="665">
          <thead><tr><th>类型</th><th>U9C 料号</th><th>现有绑定</th><th>结果</th><th>复核说明</th><th>操作</th></tr></thead>
          <tbody>
            <tr v-for="row in protection" :key="row.kind">
              <td>{{ kindLabels[row.kind] }}</td><td>{{ row.sourceCode || '—' }}</td><td>{{ row.currentCode || '—' }}</td>
              <td>{{ protectionLabels[row.state] }}</td><td>{{ row.message ? userErrorMessage(row.message) : '—' }}</td>
              <td>
                <el-button v-if="row.state === 'missing' && row.stamp" link type="primary" :disabled="busy"
                  :aria-label="kindLabels[row.kind] + '确认无旧料号'" @click="inspect(row)">确认无旧料号</el-button>
                <template v-else>—</template>
              </td>
            </tr>
          </tbody>
        </table>
        <p v-else-if="!error">没有需要确认的新建条件。</p>
      </template>
    </section>
    <template #footer>
      <el-button type="danger" :disabled="busy" @click="open = false">关闭</el-button>
      <el-button v-if="choiceKinds.length" type="primary" data-pdm-primary :disabled="!canPreview || busy" :loading="busy" @click="reviewChoices">核对候选</el-button>
      <el-button v-else-if="error" :disabled="busy" @click="inspect()">重新核对</el-button>
    </template>
  </el-dialog>
</template>

<style scoped>
.history-review { display:grid; grid-template-columns:minmax(0,1fr); gap:12px; max-height:65vh; overflow:auto; font-size:var(--pdm-font-size-body); line-height:1.6 }
.history-review p { margin:0; color:var(--pdm-text-soft) }
.history-review label { display:grid; grid-template-columns:70px 1fr; align-items:center }
.history-review table { width:100%; min-width:665px; border-collapse:collapse }
.history-review td, .history-review th { padding:8px; border-bottom:1px solid var(--pdm-border); text-align:center; vertical-align:middle; overflow-wrap:anywhere }
.history-review th { font-size:var(--pdm-font-size-heading); background:var(--pdm-table-header) }
.history-review td:not(:nth-child(5)) { white-space:nowrap }
</style>
