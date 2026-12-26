<script setup lang="ts">
import { computed, ref, useId, watch } from 'vue'
import type { ElectricalDrawingReleaseFile, ElectricalReviewProgress } from '../types'
import ReleaseApprovalProgress from './ReleaseApprovalProgress.vue'
import ReleaseWorkspace from './ReleaseWorkspace.vue'

const props = defineProps<{
  number?: string
  status: string
  project?: string
  submitter?: string
  createdAt?: string
  publishedAt?: string | null
  progress?: ElectricalReviewProgress[] | null
  files?: ElectricalDrawingReleaseFile[]
  count?: number
  note?: string | null
  create?: boolean
  pending?: boolean
  loading?: boolean
  approving?: boolean
  error?: string
}>()
const selected = defineModel<string[]>('selected', { default: () => [] })
const draftNote = defineModel<string>('draftNote', { default: '' })
const emit = defineEmits<{ create: [] }>()
const formId = useId()
const currentPage = ref(1)
const pageSize = 50
const pages = computed(() => Math.max(1, Math.ceil((props.files?.length ?? 0) / pageSize)))
const rows = computed(() => props.files?.slice((currentPage.value - 1) * pageSize, currentPage.value * pageSize))
watch(() => props.number, () => { currentPage.value = 1 })
watch(pages, count => { currentPage.value = Math.min(currentPage.value, count) })
</script>

<template>
  <ReleaseWorkspace class="electrical-drawing-workspace" data-review-scope aria-label="电气图纸审批发布" :aria-busy="loading || pending">
    <template #actions>
      <slot name="actions" />
      <button v-if="create" :form="formId" type="submit" class="pdm-primary-action" data-pdm-primary
        :disabled="pending || loading || !selected.length">创建草稿</button>
    </template>
    <template #info>
      <section class="drawing-info" aria-label="发布详情">
        <header><strong>发布包信息</strong><span v-if="status">{{ status }}</span></header>
        <dl>
          <template v-if="project"><dt>项目</dt><dd>{{ project }}</dd></template>
          <dt>发布类型</dt><dd>电气图纸</dd>
          <template v-if="number"><dt>发布单号</dt><dd>{{ number }}</dd></template>
          <template v-if="submitter"><dt>发起人</dt><dd>{{ submitter }}</dd></template>
          <template v-if="createdAt"><dt>创建日期</dt><dd>{{ createdAt.slice(0, 10) }}</dd></template>
          <template v-if="publishedAt"><dt>发布日期</dt><dd>{{ publishedAt.slice(0, 10) }}</dd></template>
        </dl>
        <label v-if="create">发布备注<textarea v-model.trim="draftNote" rows="3" maxlength="500" :disabled="pending" /></label>
        <template v-else-if="note"><strong>发布备注</strong><p>{{ note }}</p></template>
        <slot name="info" />
      </section>
    </template>
    <template #history><slot name="history" /></template>
    <template v-if="progress?.length || $slots.review" #progress>
      <ReleaseApprovalProgress v-if="progress?.length" workspace :steps="progress" :state="status" :read-only="!approving" />
      <slot name="review" />
    </template>
    <p v-if="error" role="alert" class="pdm-inline-error">{{ error }}</p>
    <p v-if="loading && !rows?.length" role="status">正在读取电气图纸…</p>
    <component :is="create ? 'form' : 'section'" v-else-if="create || number" :id="formId" class="drawing-release-files"
      :aria-label="create ? '选择主项目电气图纸' : '本次发布图纸'" @submit.prevent="emit('create')">
      <header>
        <strong v-if="create">选择主项目电气图纸（PDF，已选 {{ selected.length }} 份）</strong>
        <strong v-else>{{ approving ? '审批图纸' : '图纸清单' }}（{{ count ?? files?.length ?? 0 }} 份）</strong>
        <slot name="tools" />
      </header>
      <p v-if="!rows?.length && !error">{{ create ? '电气图纸目录暂无可发布的 PDF。' : '本单仅显示图纸份数。' }}</p>
      <div v-else-if="rows?.length" class="pdm-table-scroll" tabindex="0" :aria-label="create ? '候选电气图纸' : '冻结的电气图纸'">
        <table class="pdm-edit-table">
          <colgroup><col class="drawing-index"><col><col class="drawing-version"><col v-if="$slots.file" class="drawing-actions"></colgroup>
          <thead><tr><th>{{ create ? '选择' : '序号' }}</th><th>文件名称</th><th>{{ publishedAt ? '归档版本' : '版本' }}</th><th v-if="$slots.file">操作</th></tr></thead>
          <tbody><tr v-for="(file, index) in rows" :key="file.versionId">
            <td v-if="create"><input v-model="selected" type="checkbox" :value="file.versionId" :aria-label="`选择 ${file.fileName}`" :disabled="pending"></td>
            <td v-else>{{ (currentPage - 1) * pageSize + index + 1 }}</td>
            <td class="drawing-filename">{{ file.fileName }}</td><td>V{{ file.versionNumber }}</td>
            <td v-if="$slots.file"><slot name="file" :file="file" /></td>
          </tr></tbody>
        </table>
      </div>
      <nav v-if="pages > 1" aria-label="图纸分页">
        <button type="button" class="pdm-secondary-action" :disabled="currentPage === 1" @click="currentPage--">上一页</button>
        <span>{{ currentPage }} / {{ pages }}</span>
        <button type="button" class="pdm-secondary-action" :disabled="currentPage >= pages" @click="currentPage++">下一页</button>
      </nav>
    </component>
    <slot v-else-if="!loading && !error" name="empty" />
  </ReleaseWorkspace>
</template>

<style scoped>
.drawing-info, .drawing-info label { display: grid; gap: 8px; min-width: 0; overflow-wrap: anywhere; }
.drawing-info header, .drawing-release-files header, .drawing-release-files nav { display: flex; align-items: center; flex-wrap: wrap; justify-content: space-between; gap: 6px; }
.drawing-info header span { color: var(--pdm-muted); }
.drawing-info dl { display: grid; grid-template-columns: auto minmax(0, 1fr); gap: 6px 12px; margin: 0; }
.drawing-info dt { color: var(--pdm-muted); }
.drawing-info dd { margin: 0; text-align: right; }
.drawing-info textarea { resize: vertical; width: 100%; min-height: 56px; border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 8px; padding: 6px 8px; color: inherit; background: var(--pdm-surface); font: inherit; }
.drawing-release-files { display: flex; flex: 1; flex-direction: column; min-width: 0; min-height: 0; gap: 8px; }
.drawing-release-files .pdm-table-scroll { overflow: auto; min-height: 0; }
.drawing-release-files nav { justify-content: flex-end; }
.drawing-release-files table { width: 100%; table-layout: fixed; }
.drawing-index { width: 52px; }
.drawing-version { width: 72px; }
.drawing-actions { width: 156px; }
.drawing-filename { overflow-wrap: anywhere; white-space: normal; }
p { margin: 0; white-space: pre-wrap; }
@media (max-width: 640px) {
  .drawing-release-files table { min-width: 340px; }
  .drawing-actions { width: 84px; }
  .drawing-index { width: 40px; }
}
</style>
