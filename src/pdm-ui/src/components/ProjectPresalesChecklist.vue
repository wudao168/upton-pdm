<script setup lang="ts">
import { computed, nextTick, ref } from 'vue'
import { Folder } from '@lucide/vue'
import { createClientUuid } from '../clientId'
import { isDefaultPresalesItem, presalesFileDragType, type ProjectApplicationPerson, type ProjectApplicationPresalesFile, type ProjectApplicationPresalesItem, type ProjectApplicationPresalesStatus } from '../projectApplications'
import UserSelect from './UserSelect'
import PersonName from './PersonName.vue'
import ProjectPresalesFileTiles from './ProjectPresalesFileTiles.vue'

const props = defineProps<{
  files: ProjectApplicationPresalesFile[]
  people?: ProjectApplicationPerson[]
  editable?: boolean
  disabled?: boolean
  supplementable?: boolean
  showInbox?: boolean
  removableFileIds?: string[]
}>()
const items = defineModel<ProjectApplicationPresalesItem[]>({ required: true })
const emit = defineEmits<{
  supplement: [item: ProjectApplicationPresalesItem]
  download: [file: ProjectApplicationPresalesFile]
  removeFile: [file: ProjectApplicationPresalesFile]
}>()
const statusLabels = { unconfirmed: '未确认', provided: '已提供', pending: '待补充', notApplicable: '不适用' } as const
const pendingCount = computed(() => items.value.filter(item => item.status === 'pending').length)
const confirmedCount = computed(() => items.value.filter(item => item.status !== 'unconfirmed').length)
const filesById = computed(() => new Map(props.files.map(file => [file.id, file])))
const inboxKey = '$unclassified'
const linkedIds = computed(() => new Set(items.value.flatMap(item => item.fileIds)))
const inboxFiles = computed(() => props.files.filter(file => !linkedIds.value.has(file.id)))
const renderedFiles = computed(() => new Map(items.value.map(item => [
  item.key, item.fileIds.flatMap(id => filesById.value.get(id) ?? []),
])))

type FileLocation = { id: string; folder: string }
const draggedFile = ref<FileLocation>()
const selected = ref<FileLocation>()
const selectedFile = computed(() => selected.value && filesById.value.get(selected.value.id))
const destinations = computed(() => [
  ...(selected.value?.folder === inboxKey ? [] : [{ key: inboxKey, name: '待分类' }]),
  ...items.value.filter(item => item.key !== selected.value?.folder).map(item => ({ key: item.key, name: item.name || '未命名资料项' })),
])
const destination = ref('')
const keepLink = ref(false)
const dropItem = ref<string>()
const fileActions = ref<HTMLElement | null>(null)
const announcement = ref('')

function startFileDrag(event: DragEvent, file: ProjectApplicationPresalesFile, folder: string) {
  if (!props.editable || props.disabled || !event.dataTransfer) return
  draggedFile.value = { id: file.id, folder }
  event.dataTransfer.effectAllowed = 'move'
  event.dataTransfer.setData(presalesFileDragType, file.id)
}
function clearDrag() {
  draggedFile.value = undefined
  dropItem.value = undefined
}
function allowFileDrop(event: DragEvent, folder: string) {
  const data = event.dataTransfer
  if (!props.editable || props.disabled || !draggedFile.value || draggedFile.value.folder === folder
    || !data?.types.includes(presalesFileDragType)) return
  event.preventDefault()
  data.dropEffect = 'move'
  dropItem.value = folder
}
function leaveFileDrop(event: DragEvent, folder: string) {
  const next = event.relatedTarget
  if (dropItem.value === folder && !(next instanceof Node && (event.currentTarget as HTMLElement).contains(next)))
    dropItem.value = undefined
}
function dropFile(event: DragEvent, folder: string) {
  const source = draggedFile.value
  clearDrag()
  if (!source || event.dataTransfer?.getData(presalesFileDragType) !== source.id) return
  event.preventDefault()
  relocateFile(source, folder)
}

function detachFile(item: ProjectApplicationPresalesItem, id: string): Partial<ProjectApplicationPresalesItem> {
  const fileIds = item.fileIds.filter(value => value !== id)
  return { fileIds, status: item.status === 'provided' && !fileIds.length ? 'unconfirmed' : item.status }
}
function relocateFile(source: FileLocation, target: string, retainSource = false) {
  const file = filesById.value.get(source.id)
  const targetItem = items.value.find(item => item.key === target)
  if (!props.editable || props.disabled || !file || source.folder === target || (target !== inboxKey && !targetItem)) return
  items.value = items.value.map(item => {
    if (item.key === source.folder && !retainSource && item.fileIds.includes(source.id))
      return { ...item, ...detachFile(item, source.id), confirmedByName: null, confirmedAt: null }
    if (item.key === target && !item.fileIds.includes(source.id))
      return { ...item, fileIds: [...item.fileIds, source.id], confirmedByName: null, confirmedAt: null }
    return item
  })
  announcement.value = targetItem ? `「${file.fileName}」已归入${targetItem.name || '资料项'}。`
    : linkedIds.value.has(file.id) ? `「${file.fileName}」已移出当前资料项，仍关联其他资料项。`
      : `「${file.fileName}」已移回待分类。`
  selected.value = undefined
}
function openFile(file: ProjectApplicationPresalesFile, folder: string) {
  if (!props.editable) return emit('download', file)
  if (props.disabled) return
  selected.value = { id: file.id, folder }
  destination.value = ''
  keepLink.value = false
  void nextTick(() => fileActions.value?.querySelector<HTMLElement>('input')?.focus())
}
function applyFileLocation() {
  if (selected.value && destination.value) {
    relocateFile(selected.value, destination.value, keepLink.value && destination.value !== inboxKey)
  }
}
function change(item: ProjectApplicationPresalesItem, update: Partial<ProjectApplicationPresalesItem>) {
  items.value = items.value.map(row => row.key === item.key ? { ...row, ...update, confirmedByName: null, confirmedAt: null } : row)
}
function addItem() {
  items.value = [...items.value, { key: createClientUuid(), name: '', status: 'unconfirmed', fileIds: [] }]
}
function remove(item: ProjectApplicationPresalesItem) {
  items.value = items.value.filter(row => row.key !== item.key)
}
</script>

<template>
  <section class="presales-checklist" aria-label="售前资料确认清单">
    <div v-if="editable || (showInbox && inboxFiles.length)" class="presales-checklist__inbox" role="region" aria-label="待分类文件"
      :class="{ 'is-file-drop-target': dropItem === inboxKey }"
      @dragover="allowFileDrop($event, inboxKey)" @dragleave="leaveFileDrop($event, inboxKey)" @drop="dropFile($event, inboxKey)">
      <header class="presales-checklist__heading">
        <strong>待分类 <small>{{ inboxFiles.length }} 份</small></strong>
        <slot name="upload" />
      </header>
      <ProjectPresalesFileTiles :files="inboxFiles" :draggable="editable" :disabled="disabled" actionable
        :selected-id="selected?.folder === inboxKey ? selected.id : undefined" @open="openFile($event, inboxKey)"
        @dragstart="(event, file) => startFileDrag(event, file, inboxKey)" @dragend="clearDrag">
        <template #empty><span class="presales-checklist__empty">暂无待分类文件</span></template>
      </ProjectPresalesFileTiles>
    </div>
    <header v-if="items.length || editable" class="presales-checklist__toolbar">
      <strong>已确认 {{ confirmedCount }} / {{ items.length }} 项</strong>
      <span v-if="pendingCount" class="presales-checklist__pending">待补 {{ pendingCount }} 项</span>
      <button v-if="editable" type="button" data-pdm-primary class="pdm-primary-action" :disabled="disabled || items.length >= 40" @click="addItem">添加资料项</button>
    </header>
    <ul v-if="items.length" :class="{ 'presales-checklist__folders': editable || showInbox || supplementable }">
      <li v-for="(item, index) in items" :key="item.key" :data-presales-key="item.key" tabindex="-1"
        :class="{ 'is-file-drop-target': dropItem === item.key }"
        @dragover="allowFileDrop($event, item.key)" @dragleave="leaveFileDrop($event, item.key)" @drop="dropFile($event, item.key)">
        <div class="presales-checklist__heading">
          <label v-if="editable && !isDefaultPresalesItem(item.key)">
            <el-input :model-value="item.name" :maxlength="100" :disabled="disabled" :aria-label="`第 ${index + 1} 项资料名称`" placeholder="资料名称"
              @update:model-value="(name: string) => change(item, { name })" />
          </label>
          <strong v-else><Folder :size="15" aria-hidden="true" /> {{ item.name }} <small>{{ item.fileIds.length }} 份</small></strong>
          <el-select v-if="editable" :model-value="item.status" :disabled="disabled" :aria-label="`${item.name || '资料'}确认状态`"
            @update:model-value="(status: ProjectApplicationPresalesStatus) => change(item, { status })">
            <el-option v-for="(label, status) in statusLabels" :key="status" :value="status" :label="label" />
          </el-select>
          <span v-else class="pdm-status" :class="item.status === 'provided' ? 'is-ok' : item.status === 'pending' ? 'is-warn' : ''">{{ statusLabels[item.status] }}</span>
          <button v-if="editable && !isDefaultPresalesItem(item.key)" type="button" class="pdm-danger-action" :disabled="disabled" @click="remove(item)">移除</button>
          <button v-if="supplementable && (item.status === 'pending' || item.status === 'unconfirmed')" type="button" class="pdm-secondary-action" :disabled="disabled" @click="$emit('supplement', item)">补充资料</button>
        </div>
        <ProjectPresalesFileTiles :files="renderedFiles.get(item.key) ?? []" :draggable="editable" :disabled="disabled" actionable
          :selected-id="selected?.folder === item.key ? selected.id : undefined"
          @open="openFile($event, item.key)" @dragstart="(event, file) => startFileDrag(event, file, item.key)" @dragend="clearDrag">
          <template #empty><span v-if="!item.fileIds.length" class="presales-checklist__empty">{{ editable ? '将文件拖到这里' : '暂无文件' }}</span></template>
        </ProjectPresalesFileTiles>
        <div v-for="id in item.fileIds.filter(id => !filesById.has(id))" :key="id" class="presales-checklist__heading">
          <small>附件待核对</small>
          <button v-if="editable" type="button" class="pdm-text-action" :disabled="disabled" @click="change(item, detachFile(item, id))">移除失效关联</button>
        </div>
        <div v-if="editable && (item.status === 'pending' || item.status === 'notApplicable')" class="presales-checklist__fields">
          <label v-if="item.status === 'pending' || item.status === 'notApplicable'" class="presales-checklist__wide">
            <span>{{ item.status === 'pending' ? '待补原因' : '不适用原因' }}</span>
            <el-input :model-value="item.note ?? ''" type="textarea" :maxlength="500" :disabled="disabled" :aria-label="`${item.name}的原因`"
              @update:model-value="(note: string) => change(item, { note })" />
          </label>
          <template v-if="item.status === 'pending'">
            <label><span>补件人</span>
              <UserSelect :model-value="item.responsible ?? ''" filterable :disabled="disabled" :aria-label="`${item.name}的补件人`" @update:model-value="(responsible: unknown) => change(item, { responsible: String(responsible ?? '') })">
                <el-option v-for="person in people ?? []" :key="person.username" :value="person.username" :label="person.displayName" />
              </UserSelect>
            </label>
            <label><span>预计日期</span>
              <el-date-picker :model-value="item.dueDate ?? null" type="date" value-format="YYYY-MM-DD" format="YYYY-MM-DD" :disabled="disabled"
                :aria-label="`${item.name}的预计日期`" @update:model-value="(dueDate: unknown) => change(item, { dueDate: typeof dueDate === 'string' ? dueDate : null })" />
            </label>
          </template>
        </div>
        <template v-if="!editable">
          <p v-if="item.note">{{ item.note }}</p>
          <p v-if="item.status === 'pending'">
            补件人 <PersonName :name="item.responsibleName || '姓名待补充'" /> · {{ item.dueDate }}
          </p>
          <p v-if="item.confirmedAt" class="presales-checklist__confirmation">
            <PersonName :name="item.confirmedByName || '姓名待补充'" /> · {{ new Date(item.confirmedAt).toLocaleString('zh-CN', { hour12: false }) }}
          </p>
        </template>
      </li>
    </ul>
    <div v-if="editable && selectedFile" ref="fileActions" class="presales-checklist__file-actions" aria-label="文件操作">
      <strong>{{ selectedFile.fileName }}</strong>
      <el-select v-model="destination" aria-label="移至资料项" placeholder="移至资料项" :disabled="disabled">
        <el-option v-for="folder in destinations" :key="folder.key" :label="folder.name" :value="folder.key" />
      </el-select>
      <el-checkbox v-if="selected?.folder !== inboxKey && destination && destination !== inboxKey" v-model="keepLink" :disabled="disabled">保留原关联</el-checkbox>
      <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="disabled || !destination" @click="applyFileLocation">{{ keepLink && destination !== inboxKey ? '关联' : '移动' }}</button>
      <button v-if="removableFileIds?.includes(selectedFile.id)" type="button" class="pdm-danger-action" :disabled="disabled"
        :aria-label="`移除 ${selectedFile.fileName}`" @click="emit('removeFile', selectedFile)">移除文件</button>
      <button type="button" class="pdm-secondary-action" @click="selected = undefined">关闭</button>
    </div>
    <small v-if="announcement" class="presales-checklist__announcement" role="status">{{ announcement }}</small>
  </section>
</template>

<style scoped>
.presales-checklist { display: grid; gap: 8px; margin-block: 8px; container-type: inline-size; }
.presales-checklist__toolbar, .presales-checklist__heading, .presales-checklist__file-actions { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
.presales-checklist__toolbar button { margin-inline-start: auto; }
.presales-checklist ul { display: grid; gap: 6px; list-style: none; margin: 0; padding: 0; }
.presales-checklist .presales-checklist__folders { grid-template-columns: repeat(2, minmax(0, 1fr)); }
@container (max-width: 476px) {
  .presales-checklist .presales-checklist__folders { grid-template-columns: minmax(0, 1fr); }
}
.presales-checklist li, .presales-checklist__inbox {
  display: grid; align-content: start; min-width: 0; gap: 6px; padding: 8px;
  border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 10px;
  background: color-mix(in srgb, var(--pdm-theme-accent) 3%, var(--pdm-surface));
}
.presales-checklist li:focus-visible { outline: 2px solid var(--el-color-primary); outline-offset: -2px; }
.presales-checklist .is-file-drop-target { border-color: var(--pdm-theme-accent); background: var(--pdm-theme-accent-soft); }
.presales-checklist p { margin: 0; overflow-wrap: anywhere; }
.presales-checklist__heading strong, .presales-checklist__heading label { margin-inline-end: auto; min-width: 0; }
.presales-checklist__heading strong { display: inline-flex; align-items: center; gap: 5px; flex-wrap: wrap; }
.presales-checklist__heading svg { color: var(--pdm-theme-accent); flex: none; }
.presales-checklist__heading small { color: var(--pdm-muted); font-weight: 400; white-space: nowrap; }
.presales-checklist__heading :deep(.el-select) { width: 92px; }
.presales-checklist__fields { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(180px, 100%), 1fr)); gap: 8px; }
.presales-checklist__fields label { display: grid; gap: 4px; min-width: 0; }
.presales-checklist__fields :deep(.el-input), .presales-checklist__fields :deep(.el-select) { width: 100%; }
.presales-checklist__wide { grid-column: 1 / -1; }
.presales-checklist__pending { color: var(--el-color-warning-dark-2); }
.presales-checklist__confirmation { font-size: var(--pdm-font-size-caption); color: var(--pdm-muted); }
.presales-checklist__empty {
  display: grid; place-items: center; width: 100%; min-height: 59px; color: var(--pdm-muted);
  border: 1px dashed var(--pdm-container-border, var(--pdm-border)); border-radius: 8px;
  font-size: var(--pdm-font-size-caption);
}
.presales-checklist__file-actions { padding: 8px; border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 8px; }
.presales-checklist__file-actions strong { flex-basis: 100%; overflow-wrap: anywhere; }
.presales-checklist__file-actions :deep(.el-select) { width: 150px; }
.presales-checklist__announcement { color: var(--pdm-muted); font-size: var(--pdm-font-size-caption); }
</style>
