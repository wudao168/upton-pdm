<script setup lang="ts">
import { computed, reactive, ref, shallowRef } from 'vue'
import { ElMessageBox } from 'element-plus'
import { PdmDatePicker } from '../datePickers'
import { downloadSupplyEvidence, uploadSupplyEvidence, type SupplyDetail, type SupplyEvidence, type SupplyRow, type SupplyVisit } from '../productionSupply'
import SupplyDetailTable from './SupplyDetailTable.vue'

const props = defineProps<{ mode: 'files' | 'visits'; details: SupplyDetail; row: SupplyRow; token: string; editable: boolean; saving: boolean; focusVisit?: string;
  commit: (action: string, input: Record<string, unknown>) => Promise<boolean>;
  perform: (key: string, task: (id: string) => Promise<unknown>) => Promise<boolean> }>()
const file = shallowRef<File>()
const fileInputs = ref<HTMLInputElement>()
const photoFor = ref('')
const kind = ref('送货单')
const editVisit = ref(false)
const draft = reactive({ id: '', date: '', place: '', note: '', purpose: '', approvalRef: '' })
const orderedVisits = computed(() => [...props.details.visits].reverse().sort((a, b) =>
  Number(b.id === props.focusVisit) - Number(a.id === props.focusVisit)))
const notice = ref('')
let fileSequence = 0
const files = computed(() => props.details.files.filter(file => !file.visitId))
const photoFiles = computed(() => {
  const groups = new Map<string, SupplyEvidence[]>()
  for (const file of props.details.files) {
    if (file.visitId) {
      const list = groups.get(file.visitId)
      if (list) list.push(file)
      else groups.set(file.visitId, [file])
    }
  }
  return groups
})
const time = (value: string) => new Date(value).toLocaleString('zh-CN', { hour12: false })

function startVisit(visit?: SupplyVisit) {
  Object.assign(draft, { id: visit?.id ?? '', date: visit?.date ?? props.details.today, place: visit?.place ?? '', note: visit?.note ?? '',
    purpose: visit?.purpose ?? '', approvalRef: visit?.approvalRef ?? '' })
  editVisit.value = true
}

async function saveVisit() {
  const { id, ...visit } = draft
  if (await props.commit('Visit', { itemId: id || null, visit }))
    editVisit.value = false
}

function selected(event: Event) {
  const input = event.target as HTMLInputElement
  file.value = input.files?.[0]
  input.value = ''
  fileSequence++
}
function choosePhoto(id: string) { photoFor.value = id; file.value = undefined }
async function upload() {
  const upload = file.value
  if (!upload || !props.editable) return
  if (upload.size <= 0 || upload.size > 10 * 1024 * 1024) {
    notice.value = '单个附件必须大于零且不超过 10 MB。'
    return
  }
  notice.value = ''
  const visit = photoFor.value || undefined
  const category = visit ? '现场照片' : kind.value
  if (await props.perform(JSON.stringify(['Upload', fileSequence, visit, category, props.row.version]),
    requestId => uploadSupplyEvidence(props.token, props.row, upload, category, requestId, visit))) {
    file.value = undefined
    photoFor.value = ''
  }
}
async function fetchFile(file: SupplyEvidence) {
  notice.value = ''
  try { await downloadSupplyEvidence(props.token, props.row, file) }
  catch (cause) {
    if (!(cause instanceof DOMException && cause.name === 'AbortError')) notice.value = '无法下载附件，请核对授权和网络后刷新。'
  }
}
async function remove(action: 'RemoveVisit' | 'RemoveFile', id: string) {
  try {
    await ElMessageBox.confirm(action === 'RemoveFile' ? '确认从跟单详情移除此附件？' : '确认移除此现场记录及关联照片？',
      '确认移除', { type: 'warning', confirmButtonText: '移除', cancelButtonText: '取消' })
    await props.commit(action, { itemId: id })
  } catch { /* 用户取消 */ }
}
</script>

<template>
  <section class="supply-detail-section">
    <h3 v-if="mode === 'visits'">现场追踪记录</h3>
    <p v-if="notice" role="alert" class="supply-detail-danger">{{ notice }}</p>
    <template v-if="mode === 'visits'">
      <button v-if="editable && !editVisit" data-pdm-primary :disabled="saving" @click="startVisit()">新增现场记录</button>
      <form v-if="editable && editVisit" class="supply-editor" @submit.prevent="saveVisit">
        <label>现场日期<PdmDatePicker v-model="draft.date" type="date" value-format="YYYY-MM-DD" /></label>
        <label>地点<input v-model="draft.place" maxlength="120" required></label>
        <label>出差事由<input v-model="draft.purpose" maxlength="500"></label>
        <label>审批单号<input v-model="draft.approvalRef" maxlength="100"></label>
        <label>进度及说明<input v-model="draft.note" maxlength="500" required></label>
        <button data-pdm-primary :disabled="saving">保存</button>
        <button type="button" class="pdm-secondary-action" @click="editVisit = false">取消</button>
      </form>
      <SupplyDetailTable :columns="['日期','地点','出差事由','审批单号','进度及说明','登记人 / 最近修改','照片','操作']" :empty="!details.visits.length" :min-width="940">
        <tr v-for="visit in orderedVisits" :key="visit.id">
          <td><strong v-if="visit.id === focusVisit">当前记录 · </strong>{{ visit.date }}</td><td>{{ visit.place }}</td>
          <td>{{ visit.purpose || '—' }}</td><td>{{ visit.approvalRef || '—' }}</td><td>{{ visit.note }}</td>
          <td>{{ visit.actor }}<div v-if="visit.editedAt">{{ visit.editedBy }} · {{ new Date(visit.editedAt).toLocaleString('zh-CN') }}</div></td>
          <td><div v-for="photo in photoFiles.get(visit.id)" :key="photo.id">
            <button class="pdm-text-action" @click="fetchFile(photo)">{{ photo.name }}</button>
            <button v-if="editable" class="pdm-text-action pdm-danger-action" :disabled="saving" @click="remove('RemoveFile', photo.id)">移除</button>
          </div><template v-if="!photoFiles.get(visit.id)?.length">—</template></td>
          <td><template v-if="editable"><button class="pdm-text-action" :disabled="saving" @click="startVisit(visit)">编辑</button>
            <button class="pdm-text-action" :disabled="saving" @click="choosePhoto(visit.id)">加照片</button>
            <button class="pdm-text-action pdm-danger-action" :disabled="saving" @click="remove('RemoveVisit', visit.id)">移除</button></template>
          </td>
        </tr>
      </SupplyDetailTable>
    </template>
    <SupplyDetailTable v-else :columns="['附件类型','文件名','大小','上传人','上传时间','操作']" :empty="!files.length" :min-width="650">
      <tr v-for="item in [...files].reverse()" :key="item.id">
        <td>{{ item.kind }}</td><td>{{ item.name }}</td><td>{{ (item.length / 1024).toFixed(1) }} KB</td>
        <td>{{ item.actor }}</td><td>{{ time(item.recordedAt) }}</td>
        <td><button class="pdm-text-action" @click="fetchFile(item)">下载</button>
          <button v-if="editable" class="pdm-text-action pdm-danger-action" :disabled="saving" @click="remove('RemoveFile', item.id)">移除</button></td>
      </tr>
    </SupplyDetailTable>
    <form v-if="editable && (mode === 'files' || photoFor)" class="supply-editor" @submit.prevent="upload">
      <label v-if="mode === 'files'">附件类型<select v-model="kind"><option v-for="item in details.attachmentKinds.filter(x => x !== '现场照片')" :key="item">{{ item }}</option></select></label>
      <span v-else>现场照片 · {{ details.visits.find(x => x.id === photoFor)?.place }}</span>
      <input ref="fileInputs" type="file" class="supply-file-input" tabindex="-1"
        :accept="mode === 'visits' ? '.jpg,.jpeg,.png' : '.pdf,.jpg,.jpeg,.png,.xlsx,.docx,.txt,.csv'" @change="selected">
      <button type="button" data-pdm-primary :disabled="saving" @click="fileInputs?.click()">选择文件</button>
      <span>{{ file?.name || '未选择文件' }}</span>
      <button data-pdm-primary :disabled="saving || !file">上传</button>
      <button v-if="photoFor" type="button" class="pdm-secondary-action" @click="photoFor = ''; file = undefined">取消</button>
    </form>
  </section>
</template>
