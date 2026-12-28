<script setup lang="ts">
import { computed, ref } from 'vue'
import { createClientUuid } from '../clientId'
import { isDefaultPresalesItem, presalesFileDragType, type ProjectApplicationPerson, type ProjectApplicationPresalesFile, type ProjectApplicationPresalesItem, type ProjectApplicationPresalesStatus } from '../projectApplications'
import UserSelect from './UserSelect'
import PersonName from './PersonName.vue'

const props = defineProps<{
  files: ProjectApplicationPresalesFile[]
  people?: ProjectApplicationPerson[]
  editable?: boolean
  disabled?: boolean
  supplementable?: boolean
}>()
const items = defineModel<ProjectApplicationPresalesItem[]>({ required: true })
defineEmits<{ supplement: [item: ProjectApplicationPresalesItem]; download: [file: ProjectApplicationPresalesFile] }>()
const statusLabels = { unconfirmed: '未确认', provided: '已提供', pending: '待补充', notApplicable: '不适用' } as const
const pendingCount = computed(() => items.value.filter(item => item.status === 'pending').length)
const confirmedCount = computed(() => items.value.filter(item => item.status !== 'unconfirmed').length)
const filesById = computed(() => new Map(props.files.map(file => [file.id, file])))
const dropItem = ref<string>()

function allowFileDrop(event: DragEvent, item: ProjectApplicationPresalesItem) {
  const data = event.dataTransfer
  if (!props.editable || props.disabled || !data?.types.includes(presalesFileDragType)) return
  event.preventDefault()
  data.dropEffect = 'copy'
  dropItem.value = item.key
}

function leaveFileDrop(event: DragEvent, item: ProjectApplicationPresalesItem) {
  const next = event.relatedTarget
  if (dropItem.value === item.key && !(next instanceof Node && (event.currentTarget as HTMLElement).contains(next)))
    dropItem.value = undefined
}

function linkDroppedFile(event: DragEvent, item: ProjectApplicationPresalesItem) {
  dropItem.value = undefined
  const id = event.dataTransfer?.getData(presalesFileDragType)
  if (!props.editable || props.disabled || !id || !filesById.value.has(id)) return
  event.preventDefault()
  if (!item.fileIds.includes(id)) change(item, { fileIds: [...item.fileIds, id] })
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
function fileLabel(id: string) { return filesById.value.get(id)?.fileName ?? '附件待核对' }
</script>

<template>
  <section class="presales-checklist" aria-label="售前资料确认清单">
    <header>
      <strong>已确认 {{ confirmedCount }} / {{ items.length }} 项</strong>
      <span v-if="pendingCount" class="presales-checklist__pending">待补 {{ pendingCount }} 项</span>
      <button v-if="editable" type="button" data-pdm-primary class="pdm-primary-action" :disabled="disabled || items.length >= 40" @click="addItem">添加资料项</button>
    </header>
    <ul>
      <li v-for="(item, index) in items" :key="item.key" :data-presales-key="item.key" tabindex="-1"
        :class="{ 'is-file-drop-target': dropItem === item.key }"
        @dragenter="allowFileDrop($event, item)" @dragover="allowFileDrop($event, item)"
        @dragleave="leaveFileDrop($event, item)" @drop="linkDroppedFile($event, item)">
        <div class="presales-checklist__heading">
          <label v-if="editable && !isDefaultPresalesItem(item.key)">
            <el-input :model-value="item.name" :maxlength="100" :disabled="disabled" :aria-label="`第 ${index + 1} 项资料名称`" placeholder="资料名称"
              @update:model-value="(name: string) => change(item, { name })" />
          </label>
          <strong v-else>{{ item.name }}</strong>
          <el-select v-if="editable" :model-value="item.status" :disabled="disabled" :aria-label="`${item.name || '资料'}确认状态`"
            @update:model-value="(status: ProjectApplicationPresalesStatus) => change(item, { status })">
            <el-option v-for="(label, status) in statusLabels" :key="status" :value="status" :label="label" />
          </el-select>
          <span v-else class="pdm-status" :class="item.status === 'provided' ? 'is-ok' : item.status === 'pending' ? 'is-warn' : ''">{{ statusLabels[item.status] }}</span>
          <button v-if="editable && !isDefaultPresalesItem(item.key)" type="button" class="pdm-danger-action" :disabled="disabled" @click="remove(item)">移除</button>
          <button v-if="supplementable && (item.status === 'pending' || item.status === 'unconfirmed')" type="button" class="pdm-secondary-action" :disabled="disabled" @click="$emit('supplement', item)">补充资料</button>
        </div>
        <div v-if="editable && (item.status !== 'unconfirmed' || files.length || item.fileIds.length)" class="presales-checklist__fields">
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
          <label v-if="files.length || item.fileIds.length || item.status === 'provided' || item.status === 'pending'" class="presales-checklist__wide"><span>关联已上传文件</span>
            <el-select :model-value="item.fileIds" multiple filterable collapse-tags collapse-tags-tooltip :disabled="disabled" :aria-label="`${item.name}的附件`"
              placeholder="选择已上传文件" @update:model-value="(fileIds: string[]) => change(item, { fileIds })">
              <el-option v-for="file in files" :key="file.id" :value="file.id" :label="file.fileName" />
            </el-select>
          </label>
        </div>
        <template v-if="!editable">
          <p v-if="item.note">{{ item.note }}</p>
          <p v-if="item.status === 'pending'">
            补件人 <PersonName :name="item.responsibleName || '姓名待补充'" /> · {{ item.dueDate }}
          </p>
          <div v-if="item.fileIds.length" class="presales-checklist__files">
            <button v-for="id in item.fileIds" :key="id" type="button" class="pdm-text-action" :disabled="!filesById.has(id)" @click="$emit('download', filesById.get(id)!)">{{ fileLabel(id) }}</button>
          </div>
          <p v-if="item.confirmedAt" class="presales-checklist__confirmation">
            <PersonName :name="item.confirmedByName || '姓名待补充'" /> · {{ new Date(item.confirmedAt).toLocaleString('zh-CN', { hour12: false }) }}
          </p>
        </template>
      </li>
    </ul>
  </section>
</template>

<style scoped>
.presales-checklist { display: grid; gap: 8px; margin-block: 8px; }
.presales-checklist header, .presales-checklist__heading, .presales-checklist__files { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
.presales-checklist header button { margin-inline-start: auto; }
.presales-checklist ul { display: grid; gap: 6px; list-style: none; margin: 0; padding: 0; }
.presales-checklist li { display: grid; min-width: 0; gap: 6px; border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 8px; padding: 8px; }
.presales-checklist li:focus-visible { outline: 2px solid var(--el-color-primary); outline-offset: -2px; }
.presales-checklist li.is-file-drop-target { border-color: var(--pdm-theme-accent); background: var(--pdm-theme-accent-soft); }
.presales-checklist p { margin: 0; overflow-wrap: anywhere; }
.presales-checklist__heading strong, .presales-checklist__heading label { margin-inline-end: auto; min-width: 0; }
.presales-checklist__heading :deep(.el-select) { width: 130px; }
.presales-checklist__fields { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(180px, 100%), 1fr)); gap: 8px; }
.presales-checklist__fields label { display: grid; gap: 4px; min-width: 0; }
.presales-checklist__fields :deep(.el-input), .presales-checklist__fields :deep(.el-select) { width: 100%; }
.presales-checklist__wide { grid-column: 1 / -1; }
.presales-checklist__pending { color: var(--el-color-warning-dark-2); }
.presales-checklist__confirmation { font-size: var(--pdm-font-size-caption); color: var(--pdm-muted); }
.presales-checklist__files button { max-width: 100%; overflow-wrap: anywhere; }
</style>
