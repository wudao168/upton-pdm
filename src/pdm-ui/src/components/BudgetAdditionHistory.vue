<script setup lang="ts">
import { computed } from 'vue'
import { downloadBudgetAddition } from '../api'
import { budgetCategories, type BudgetAddition } from '../projectBudget'
import { budgetDelta } from '../applicationBudget'
import { ElMessage } from '../statusMessage'

const props = defineProps<{
  token: string
  source: { applicationId: string } | { projectId: string }
  entries: BudgetAddition[]
  category?: string
  canReverse?: boolean
}>()
const emit = defineEmits<{ close: []; reverse: [entry: BudgetAddition] }>()
const reversed = computed(() => new Set(props.entries.map(entry => entry.reversesId)))
const filtered = computed(() => props.entries.filter(e => !props.category || props.category === e.category).reverse())
const name = (key: string) => budgetCategories.find(c => c.key === key)?.name ?? key
const time = (date: string) => new Date(date).toLocaleString('zh-CN', { hour12: false })
async function download(entry: BudgetAddition) {
  if (!entry.fileName) return
  try { await downloadBudgetAddition(props.source, entry.id, entry.fileName, props.token) }
  catch (error) {
    if (!(error instanceof DOMException && error.name === 'AbortError')) ElMessage.error('附件下载失败，请检查权限和网络后重试。')
  }
}
</script>
<template>
  <el-dialog :model-value="true" :title="category ? name(category) + ' · 追加记录' : '追加记录'" width="min(680px, 95vw)" append-to-body @close="emit('close')">
    <div class="addition-history">
      <article v-for="entry in filtered" :key="entry.id">
        <header>
          <strong>{{ name(entry.category) }}</strong>
          <b :class="{ reversed: entry.reversesId }">{{ budgetDelta(entry.amount) }}</b>
          <span>{{ entry.reversesId ? '冲销' : reversed.has(entry.id) ? '已冲销' : '追加' }}</span>
          <span>{{ entry.actorName }} · {{ time(entry.at) }}</span>
        </header>
        <p>{{ entry.reason }}</p>
        <button v-if="entry.fileName" class="file" @click="download(entry)">{{ entry.fileName }}</button>
        <footer>
          <span>{{ entry.handledAt ? '已调整 · ' + entry.handledByName + ' · ' + time(entry.handledAt) : '待计划管理调整' }}</span>
          <button v-if="canReverse && !entry.reversesId && !reversed.has(entry.id)" type="button" class="pdm-danger-action" @click="emit('reverse', entry)">冲销</button>
        </footer>
      </article>
      <p v-if="!filtered.length">暂无追加记录</p>
    </div>
    <template #footer><button type="button" class="pdm-danger-action" @click="emit('close')">关闭</button></template>
  </el-dialog>
</template>
<style scoped>
.addition-history { max-height:60vh; overflow:auto; font-size:var(--pdm-font-size-body); color:var(--pdm-text); overflow-wrap:anywhere }
article { padding:12px 0; border-bottom:1px solid var(--pdm-container-border,var(--pdm-border)) }
header,footer { display:flex; align-items:center; flex-wrap:wrap; gap:8px }
header span,footer { color:var(--pdm-muted); font-size:var(--pdm-font-size-caption) }
header span:last-child,footer button { margin-left:auto }
b,.file { color:var(--pdm-green) }
.reversed { color:var(--pdm-danger) }
.file { background:none; border:0; padding:0; margin-bottom:8px; max-width:100%; overflow-wrap:anywhere; text-decoration:underline; cursor:pointer }
</style>
