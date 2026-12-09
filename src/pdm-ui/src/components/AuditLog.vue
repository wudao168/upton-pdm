<script setup lang="ts">
import PersonName from './PersonName.vue'
import SearchField from './SearchField.vue'
import { matchesUserSearch } from '../userSearch'
import ProjectTodoFields from './ProjectTodoFields.vue'
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { addProjectManagerNote, createProjectTodo } from '../api'
import { ElMessage } from '../statusMessage'
import type { AuditEntry, PdmUser, ProjectSummary } from '../types'
import { useUserDisplayName } from '../userDisplay'
import { projectRecordLogRows, projectRecordProjectId, todoRecordDetail } from '../projectRecordLog'

const displayUserName = useUserDisplayName()
const props = withDefaults(defineProps<{ entries: AuditEntry[]; projects?: Array<Pick<ProjectSummary, 'id' | 'code' | 'name'>>; users?: PdmUser[]; title?: string; description?: string; loadError?: string; loading?: boolean; hideHeading?: boolean; projectId?: string; token?: string; canAddManagerNote?: (projectId: string) => boolean; projectRecordsOnly?: boolean; projectLogOnly?: boolean }>(), {
  title: '审计查询',
  description: '查看、下载、恢复、存档、审批和发布操作均保留审计记录。',
  hideHeading: false,
})
const emit = defineEmits<{ refresh: []; retry: [] }>()
const projectRecordDrawerOpen = ref(false)
const managerNote = ref('')
const savingManagerNote = ref(false)
const savedManagerNote = ref(false)
const sourceNoteId = ref<string>()
const noteProjectId = ref('')
const todoDueDate = ref<string>()
const todoRecipients = ref<string[]>([])
const projectFilter = ref('')
const recordTypeFilter = ref('')
const query = ref('')
let editGeneration = 0
const projectById = computed(() => new Map((props.projects ?? []).map(project => [project.id, project])))
const noteProjects = computed(() => props.projects?.length ? props.projects : [])
const canAddManagerNoteFor = (projectId: string) => props.canAddManagerNote?.(projectId) === true
const writableNoteProjects = computed(() => noteProjects.value.filter(project => canAddManagerNoteFor(project.id)))
const defaultNoteProjectId = computed(() => props.projectId && canAddManagerNoteFor(props.projectId)
  ? props.projectId : writableNoteProjects.value[0]?.id ?? '')
const canSaveNote = computed(() => noteProjectId.value === defaultNoteProjectId.value && !!noteProjectId.value
  || writableNoteProjects.value.some(project => project.id === noteProjectId.value))
const todoRecipientCandidates = computed(() => (props.users ?? []).filter(user => user.isActive)
  .sort((left, right) => left.displayName.localeCompare(right.displayName, 'zh-CN')))
const displayedEntries = computed(() => {
  const normalizedQuery = query.value.trim().toLocaleLowerCase()
  const records = props.projectRecordsOnly ? projectRecordLogRows(props.entries.filter(props.projectLogOnly ? isProjectLog : isProjectRecord)) : props.entries
  return records.filter(entry => !projectFilter.value || projectRecordProjectId(entry) === projectFilter.value)
    .filter(entry => !recordTypeFilter.value || projectRecordLabel(entry) === recordTypeFilter.value)
    .filter(entry => {
      if (!normalizedQuery) return true
      const project = recordProject(entry)
      return matchesUserSearch(props.users?.find(user => user.username === entry.actor)?.displayName ?? entry.actor, normalizedQuery, entry.actor)
        || [entry.detail, entry.actor, project?.code, project?.name]
        .some(value => value?.toLocaleLowerCase().includes(normalizedQuery))
    })
    .map(entry => ({
      entry,
      todo: props.projectRecordsOnly && entry.action === 'project.todo.create' ? todoRecordDetail(entry) : null,
    }))
})

watch([() => props.projectId, () => props.token], () => {
  editGeneration++
  projectRecordDrawerOpen.value = false
  projectFilter.value = ''
})
onBeforeUnmount(() => { editGeneration++ })

defineExpose({ hasOpenPanel: () => projectRecordDrawerOpen.value })

function recordProject(entry: AuditEntry) {
  return projectById.value.get(projectRecordProjectId(entry))
}

function isProjectLog(entry: AuditEntry) {
  return entry.action === 'project.manager-note' || entry.action === 'project.todo.create'
}

function isProjectRecord(entry: AuditEntry) {
  return isProjectLog(entry)
    || entry.action === 'release-package.publish'
    || entry.action === 'project-plan.bom-release'
    || (entry.action === 'project-plan.progress' && /；100%$/.test(entry.detail))
}

function projectRecordLabel(entry: AuditEntry) {
  if (entry.action === 'project.manager-note') return '项目经理备注'
  if (entry.action === 'project.todo.create') return '待办推送'
  if (entry.action === 'project-plan.progress') return '任务完成'
  return 'BOM发布'
}

function openProjectRecordDrawer() {
  if (savingManagerNote.value) return
  editGeneration++
  noteProjectId.value = defaultNoteProjectId.value
  managerNote.value = ''
  savedManagerNote.value = false
  sourceNoteId.value = undefined
  todoDueDate.value = undefined
  todoRecipients.value = []
  projectRecordDrawerOpen.value = true
}

async function saveProjectRecord() {
  if (savingManagerNote.value) return
  if (!canSaveNote.value) return ElMessage.warning('当前账号仅可查看项目记录。')
  const projectId = noteProjectId.value
  const content = managerNote.value.trim()
  const token = props.token
  const dueDate = todoDueDate.value
  const recipients = [...todoRecipients.value]
  const run = editGeneration
  if (!token || !content) return ElMessage.warning('请输入项目备注')
  if (dueDate && !recipients.length) return ElMessage.warning('设置待办截止日期时请选择接收人')
  savingManagerNote.value = true
  try {
    let noteId = sourceNoteId.value
    if (!savedManagerNote.value) {
      const note = await addProjectManagerNote(projectId, content, token)
      noteId = note.id
      if (run === editGeneration) {
        savedManagerNote.value = true
        sourceNoteId.value = noteId
      }
    }
    if (recipients.length) await createProjectTodo(projectId, { content, dueDate, recipientUsernames: recipients, sourceNoteId: noteId }, token)
    if (run !== editGeneration) return
    managerNote.value = ''
    projectRecordDrawerOpen.value = false
    ElMessage.success(recipients.length ? `项目记录已保存，待办已推送给 ${recipients.length} 人` : '项目经理备注已记录')
    emit('refresh')
  } catch (error) {
    if (run !== editGeneration) return
    console.error('项目记录保存失败', error)
    if (savedManagerNote.value) emit('refresh')
    ElMessage.error(savedManagerNote.value ? '项目日志已保存，待办推送失败，请重试。' : '项目日志保存失败，请检查权限或网络后重试。')
  }
  finally { savingManagerNote.value = false }
}
</script>

<template>
  <section class="pdm-panel pdm-manager-panel" :aria-label="projectLogOnly ? '项目日志' : '审计查询'" :aria-busy="loading">
    <header v-if="!hideHeading && !projectLogOnly" class="pdm-manager-heading"><div><h2>{{ title }}</h2><p v-if="description">{{ description }}</p></div><button type="button" class="pdm-secondary-action" :disabled="loading" @click="$emit('refresh')">刷新</button></header>
    <div v-if="loadError" class="pdm-inline-error" role="alert">{{ loadError }} <button type="button" class="pdm-secondary-action" @click="$emit('retry')">重试</button></div>
    <div v-if="projectRecordsOnly" class="pdm-audit-record-filters" aria-label="项目记录筛选">
      <button v-if="!projectLogOnly && defaultNoteProjectId && token" type="button" class="pdm-primary-action" :disabled="savingManagerNote" @click="openProjectRecordDrawer">新增记录</button>
      <el-select v-model="projectFilter" clearable placeholder="全部项目" aria-label="筛选项目"><el-option v-for="project in noteProjects" :key="project.id" :label="`${project.code} · ${project.name}`" :value="project.id" /></el-select>
      <el-select v-model="recordTypeFilter" clearable placeholder="全部记录类型" aria-label="筛选记录类型"><el-option label="项目经理备注" value="项目经理备注" /><el-option label="待办推送" value="待办推送" /><template v-if="!projectLogOnly"><el-option label="BOM发布" value="BOM发布" /><el-option label="任务完成" value="任务完成" /></template></el-select>
      <SearchField><input v-model="query" type="search" placeholder="搜索内容、人员或项目" aria-label="搜索项目记录" /></SearchField>
      <div v-if="projectLogOnly" class="pdm-project-log-actions">
        <button v-if="defaultNoteProjectId && token" type="button" class="pdm-primary-action" :disabled="savingManagerNote" @click="openProjectRecordDrawer">新增日志</button>
        <button type="button" class="pdm-secondary-action" :disabled="loading" @click="$emit('refresh')">刷新</button>
      </div>
    </div>
    <div class="pdm-table-scroll">
      <table class="pdm-edit-table">
        <thead>
          <tr v-if="projectRecordsOnly">
            <th>{{ projectLogOnly ? '提交时间' : '时间' }}</th>
            <template v-if="projectLogOnly">
              <th>项目号</th><th>项目名称</th><th>内容</th><th>待办人</th><th>截止日期</th>
            </template>
            <th v-else>项目</th>
            <th>{{ projectLogOnly ? '提交人' : '人员' }}</th><th>记录类型</th><th v-if="!projectLogOnly">内容</th>
          </tr>
          <tr v-else><th>时间</th><th>人员</th><th>操作</th><th>对象</th><th>详情</th></tr>
        </thead>
        <tbody>
          <tr v-for="{ entry, todo } in displayedEntries" :key="entry.id">
            <template v-if="projectRecordsOnly">
              <td>{{ new Date(entry.occurredAt).toLocaleString() }}</td>
              <template v-if="projectLogOnly">
                <td>{{ recordProject(entry)?.code ?? '—' }}</td>
                <td>{{ recordProject(entry)?.name ?? '—' }}</td>
                <td style="white-space: pre-wrap; overflow-wrap: anywhere">{{ todo?.content ?? entry.detail }}</td>
                <td>{{ todo?.recipients ?? '—' }}</td>
                <td>{{ todo?.dueDate ?? '—' }}</td>
              </template>
              <td v-else>{{ recordProject(entry)?.code ?? '—' }}<small v-if="recordProject(entry)">{{ recordProject(entry)?.name }}</small></td>
              <td><PersonName :name="displayUserName(entry.actor)" /></td>
              <td>{{ projectRecordLabel(entry) }}</td>
              <template v-if="!projectLogOnly">
                <td v-if="todo">待办人：{{ todo.recipients }} · 截止日期：{{ todo.dueDate }}<small>{{ todo.content }}</small></td>
                <td v-else>{{ entry.detail }}</td>
              </template>
            </template>
            <template v-else>
              <td>{{ new Date(entry.occurredAt).toLocaleString() }}</td><td><PersonName :name="displayUserName(entry.actor)" /></td>
              <td>{{ entry.action }}</td><td>{{ entry.entityType }} · {{ entry.entityId }}</td><td>{{ entry.detail }}</td>
            </template>
          </tr>
          <tr v-if="displayedEntries.length === 0 && !loadError">
            <td :colspan="projectLogOnly && projectRecordsOnly ? 8 : 5" class="pdm-empty-info">{{ loading ? '正在读取项目日志…' : projectLogOnly ? '暂无项目日志。' : '暂无项目记录。' }}</td>
          </tr>
        </tbody>
      </table>
    </div>
    <el-drawer v-model="projectRecordDrawerOpen" class="pdm-project-record-drawer" :title="projectLogOnly ? '新增项目日志' : '新增项目记录'" size="520px" append-to-body :close-on-click-modal="!savingManagerNote" :close-on-press-escape="!savingManagerNote" :show-close="!savingManagerNote">
      <label v-if="noteProjects.length > 1" class="pdm-dialog-field">项目<el-select v-model="noteProjectId" aria-label="备注项目" placeholder="选择项目" :disabled="savingManagerNote || savedManagerNote"><el-option v-for="project in writableNoteProjects" :key="project.id" :label="`${project.code} · ${project.name}`" :value="project.id" /></el-select></label>
      <label class="pdm-dialog-field">备注内容<textarea v-model="managerNote" class="pdm-manager-note-dialog__input" maxlength="1000" rows="5" placeholder="记录进度、风险或需要跟进的事项" aria-label="项目备注内容" :disabled="savingManagerNote || savedManagerNote" /></label>
      <ProjectTodoFields v-model:due-date="todoDueDate" v-model:recipients="todoRecipients" :users="todoRecipientCandidates" :pending="savingManagerNote" />
      <template #footer><el-button :disabled="savingManagerNote" @click="projectRecordDrawerOpen=false">{{ savedManagerNote ? '关闭' : '取消' }}</el-button><el-button type="primary" :disabled="!canSaveNote" :loading="savingManagerNote" @click="saveProjectRecord">{{ savedManagerNote ? '重试待办' : '保存记录' }}</el-button></template>
    </el-drawer>
  </section>
</template>
