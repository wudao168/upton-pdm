<script setup lang="ts">
import { compareProjectChildren } from '../projectOrder'
import { computed, reactive, ref, useId } from 'vue'
import { PdmApiError } from '../api'
import { ElMessage } from '../statusMessage'
import { canCreateProjectChildren, canEditProjectDetails, maxProjectQuantity, projectDetailLabels, validProjectQuantity } from '../projectDetails'
import { useChildProjectCodePreview } from '../composables/useChildProjectCodePreview'
import type { CreateSubprojectInput, OrganizationDirectory, PdmCustomer, ProjectDetailsSnapshot, ProjectNumberingOptions, ProjectSummary, UpdateProjectInput } from '../types'
import ChildProjectBatchPaste from './ChildProjectBatchPaste.vue'
import CompanyNameField from './CompanyNameField.vue'

const props = defineProps<{
  projects: ProjectSummary[]
  customers?: PdmCustomer[]
  numberingOptions?: ProjectNumberingOptions
  directory: OrganizationDirectory
  pending?: boolean
  token?: string
  canCreateSubproject?: boolean
  onSave: (id: string, input: UpdateProjectInput) => Promise<ProjectSummary>
}>()
const formId = `project-details-${useId()}`
const selected = ref<ProjectSummary>()
const open = ref(false)
const saving = ref(false)
const busy = computed(() => saving.value || props.pending)
const project = computed(() => props.projects.find(item => item.id === selected.value?.id) ?? selected.value)
const form = reactive({ name: '', projectAlias: '', signedDate: '', quantity: 1 })
type ChildDraft = { name: string; projectAlias: string; quantity: number; expected: ProjectDetailsSnapshot }
const childDrafts = ref<Record<string, ChildDraft>>({})
const expected = ref<ProjectDetailsSnapshot>()
const pasteOpen = ref(false)
const newRows = ref<Array<CreateSubprojectInput & { id: number }>>([])
let nextNewRowId = 0
const organization = computed(() => props.numberingOptions?.organizations.find(item => item.id === project.value?.organizationId)
  ?? props.directory.organizations.find(item => item.id === project.value?.organizationId))
const labels = computed(() => project.value && projectDetailLabels(project.value, props.numberingOptions, organization.value, props.customers ?? []))
const children = computed(() => {
  const item = project.value
  if (!item) return []
  return (item.parentProjectId ? [item] : props.projects.filter(child => child.parentProjectId === item.id))
    .sort(compareProjectChildren)
})
const canAdd = computed(() => Boolean(props.canCreateSubproject && project.value && canCreateProjectChildren(project.value)))
const occupiedNames = computed(() => [
  ...children.value.map(child => childDrafts.value[child.id]?.name ?? child.name),
  ...newRows.value.map(child => child.name),
])
const { codes: newCodes, pending: previewPending, error: previewError, refresh: refreshPreview } = useChildProjectCodePreview(() => {
  const parentProjectId = project.value?.id
  const count = newRows.value.length
  if (!open.value || !canAdd.value || !parentProjectId || !props.token || !count) return
  return { scope: { parentProjectId }, count, token: props.token }
})
const previewReady = computed(() => !newRows.value.length ||
  canAdd.value && !previewPending.value && newCodes.value.length === newRows.value.length)

function addPastedRows(rows: Array<Pick<CreateSubprojectInput, 'name' | 'quantity'>>) {
  newRows.value.push(...rows.map(row => ({ ...row, projectAlias: '', id: ++nextNewRowId })))
  pasteOpen.value = false
}

function removeNewRow(id: number) {
  newRows.value = newRows.value.filter(row => row.id !== id)
}

function snapshot(item: ProjectSummary): ProjectDetailsSnapshot {
  return { code: item.code, name: item.name, projectAlias: item.projectAlias ?? '', quantity: item.quantity,
    signedDate: item.signedDate?.slice(0, 10) || null }
}

function configure(item: ProjectSummary) {
  if (busy.value || !canEditProjectDetails(item)) return
  selected.value = item
  expected.value = snapshot(item)
  pasteOpen.value = false
  newRows.value = []
  Object.assign(form, { name: item.name, projectAlias: item.projectAlias || '', signedDate: item.signedDate?.slice(0, 10) ?? '', quantity: item.quantity })
  childDrafts.value = {}
  if (!item.parentProjectId) {
    for (const child of children.value) {
      if (canEditProjectDetails(child)) {
        const original = snapshot(child)
        childDrafts.value[child.id] = { name: original.name, projectAlias: original.projectAlias, quantity: original.quantity, expected: original }
      }
    }
  }
  open.value = true
}

async function save() {
  const item = project.value
  if (busy.value || pasteOpen.value || !item) return
  if (!canEditProjectDetails(item)) return ElMessage.warning('当前账号无权编辑该项目')
  const name = form.name.trim()
  if (!name) return ElMessage.warning('请填写项目名称')
  if (!validProjectQuantity(form.quantity)) return ElMessage.warning(`项目数量须为 1 至 ${maxProjectQuantity} 的整数`)
  const main = !item.parentProjectId
  if (main && (!item.organizationId || !item.projectTypeCode || item.equipmentTypeCode == null)) {
    return ElMessage.warning('项目缺少所属公司、项目类型或设备类型，请联系管理员核对项目编号资料')
  }
  const changed = Object.entries(childDrafts.value).map(([projectId, draft]) => ({
    projectId, name: draft.name.trim(), projectAlias: draft.projectAlias.trim(), quantity: draft.quantity, expected: draft.expected,
  })).filter(child => child.name !== child.expected.name || child.projectAlias !== child.expected.projectAlias
    || child.quantity !== child.expected.quantity)
  for (const child of changed) {
    if (!child.name) return ElMessage.warning(`请填写子项目 ${child.expected.code} 的名称`)
    if (!validProjectQuantity(child.quantity))
      return ElMessage.warning(`子项目 ${child.expected.code} 的数量须为 1 至 ${maxProjectQuantity} 的整数`)
  }
  const added = newRows.value.map(({ name, projectAlias, quantity }) => ({
    name: name.trim(), projectAlias: projectAlias?.trim() ?? '', quantity: Number(quantity),
  }))
  if (added.length && !canAdd.value) return ElMessage.warning('当前账号无权在此主项目下创建子项目')
  if (!previewReady.value) return ElMessage.warning('请先核对待新增子项目号')
  for (const [index, row] of added.entries()) {
    if (!row.name) return ElMessage.warning(`请填写待新增第 ${index + 1} 行的子项目名称`)
    if (!validProjectQuantity(row.quantity))
      return ElMessage.warning(`待新增第 ${index + 1} 行的数量须为 1 至 ${maxProjectQuantity} 的整数`)
  }
  saving.value = true
  try {
    await props.onSave(item.id, {
      ...(main ? { organizationId: item.organizationId, projectTypeCode: item.projectTypeCode, equipmentTypeCode: item.equipmentTypeCode } : {}),
      name, projectAlias: form.projectAlias.trim(), signedDate: main ? form.signedDate || null : null, quantity: form.quantity,
      ...(changed.length || added.length ? { expected: expected.value } : {}),
      ...(changed.length ? { children: changed } : {}),
      ...(added.length ? { newChildren: { items: added, previewCodes: [...newCodes.value] } } : {}),
    })
    open.value = false
    ElMessage.success(added.length ? `项目已保存，新增 ${added.length} 个子项目` : '项目已保存', { scope: 'page' })
  } catch (cause) {
    if (added.length && cause instanceof PdmApiError && cause.status === 409) refreshPreview()
    ElMessage.error(cause instanceof PdmApiError ? cause.message : '项目保存失败，请刷新后重试。')
  } finally {
    saving.value = false
  }
}

defineExpose({ configure })
</script>

<template>
  <el-dialog v-model="open" :title="`编辑项目 · ${project?.code ?? ''}`" width="800px"
    :close-on-click-modal="!busy" :close-on-press-escape="!busy" :show-close="!busy" @closed="selected = undefined">
    <form v-if="project && labels" :id="formId" class="pdm-project-form" aria-label="编辑PLM项目" novalidate @submit.prevent="save">
      <label>所属公司
        <CompanyNameField :name="organization?.name || project.organizationName">
          <input name="organizationId" :value="labels.organization" :title="labels.organization" readonly>
        </CompanyNameField>
      </label>
      <label>项目类型<input name="projectTypeCode" :value="labels.projectType" readonly></label>
      <label>BOM根节点类型<input name="bomItemCategoryCode" :value="labels.bomRootNode" readonly></label>
      <label>设备类型<input name="equipmentTypeCode" :value="labels.equipmentType" readonly></label>
      <label class="is-wide">客户<input name="customerId" :value="labels.customer" :title="labels.customer" readonly></label>
      <label>项目名称<input v-model="form.name" name="projectName" maxlength="200" placeholder="人工录入"></label>
      <label>项目别名<input v-model="form.projectAlias" name="projectAlias" maxlength="200" placeholder="人工录入，可选"></label>
      <label>订单日期（选填）<input v-model="form.signedDate" name="signedDate" type="date" :readonly="!!project.parentProjectId"></label>
      <label>数量<input v-model.number="form.quantity" name="quantity" type="number" min="1" :max="maxProjectQuantity" step="1"></label>
      <template v-if="project.historicalUpdatedDate || project.historicalRemarks">
        <label>原系统更新时间<input :value="project.historicalUpdatedDate || '—'" readonly></label>
        <label>交货日期<input :value="project.deliveryDate || '—'" readonly></label>
        <label class="is-wide">原系统备注<textarea :value="project.historicalRemarks || '—'" rows="3" readonly></textarea></label>
      </template>
      <section class="project-details-children is-wide" aria-label="子项目">
        <h3>子项目</h3>
        <table v-if="children.length || newRows.length" class="pdm-edit-table pdm-fit-columns" aria-label="子项目列表">
          <thead><tr><th>子项目号</th><th>子项目名称</th><th>子项目别名</th><th>数量</th><th>操作</th></tr></thead>
          <tbody>
            <tr v-for="child in children" :key="child.id">
              <td>{{ child.code }}</td>
              <template v-if="childDrafts[child.id] && canEditProjectDetails(child)">
                <td><input v-model="childDrafts[child.id].name" :aria-label="`${child.code} 子项目名称`" maxlength="200" :disabled="busy"></td>
                <td><input v-model="childDrafts[child.id].projectAlias" :aria-label="`${child.code} 子项目别名`" maxlength="200" :disabled="busy"></td>
                <td><input v-model.number="childDrafts[child.id].quantity" :aria-label="`${child.code} 数量`" type="number" min="1" :max="maxProjectQuantity" step="1" :disabled="busy"></td>
                <td>可编辑</td>
              </template>
              <template v-else>
                <td>{{ child.name }}</td><td>{{ child.projectAlias || '—' }}</td><td>{{ child.quantity }}</td><td>只读</td>
              </template>
            </tr>
            <tr v-for="(row, index) in newRows" :key="row.id">
              <td>{{ newCodes[index] || (previewPending ? '…' : '—') }}</td>
              <td><input v-model="row.name" :aria-label="`待新增第 ${index + 1} 行子项目名称`" maxlength="200" :disabled="busy || !canAdd"></td>
              <td><input v-model="row.projectAlias" :aria-label="`待新增第 ${index + 1} 行子项目别名`" maxlength="200" :disabled="busy || !canAdd"></td>
              <td><input v-model.number="row.quantity" :aria-label="`待新增第 ${index + 1} 行数量`" type="number" min="1" :max="maxProjectQuantity" step="1" :disabled="busy || !canAdd"></td>
              <td><button type="button" class="pdm-table-action pdm-danger-action" :aria-label="`移除待新增第 ${index + 1} 行`" :disabled="busy" @click="removeNewRow(row.id)">移除</button></td>
            </tr>
          </tbody>
        </table>
        <p v-else class="pdm-muted">暂无子项目</p>
        <div v-if="canAdd || newRows.length" class="project-child-actions">
          <button v-if="canAdd && !pasteOpen" type="button" class="pdm-secondary-action" :disabled="busy" @click="pasteOpen = true">批量粘贴</button>
          <span v-if="newRows.length" class="pdm-muted" aria-live="polite">待新增 {{ newRows.length }} 个子项目</span>
          <button v-if="previewError && canAdd" type="button" class="pdm-secondary-action" :disabled="busy" @click="refreshPreview">重试预览</button>
        </div>
        <ChildProjectBatchPaste v-if="pasteOpen" :disabled="busy || !canAdd" :pending-count="newRows.length"
          :occupied-names="occupiedNames" @add="addPastedRows" @cancel="pasteOpen = false" />
        <p v-if="previewError" class="pdm-muted" role="status">{{ previewError }}</p>
        <p v-else-if="newRows.length && previewReady" class="pdm-muted">请核对待新增子项目号、名称和数量后保存。</p>
      </section>
    </form>
    <template #footer><button type="button" class="pdm-secondary-action" :disabled="busy" @click="open = false">取消</button><button type="submit" :form="formId" class="pdm-primary-action" data-pdm-primary :disabled="busy || pasteOpen || !previewReady" @click.prevent="save">{{ busy ? '正在保存…' : newRows.length ? '确认并保存' : '保存' }}</button></template>
  </el-dialog>
</template>

<style scoped>
.pdm-project-form input[readonly] { background: var(--pdm-surface-muted); }
.project-details-children { display: grid; min-width: 0; gap: 10px; padding-top: 12px; border-top: 1px solid var(--pdm-container-border, var(--pdm-border)); }
.project-details-children h3 { margin: 0; color: var(--pdm-text); font-size: 13px; }
.project-details-children table { width: 100%; table-layout: fixed; }
.project-details-children td input { width: 100%; min-width: 0; box-sizing: border-box; }
.project-details-children th:first-child { width: 20%; }
.project-details-children th:nth-last-child(2) { width: 13%; }
.project-details-children th:last-child { width: 10%; }
.project-child-actions { display: flex; align-items: center; flex-wrap: wrap; gap: 10px; }
</style>
