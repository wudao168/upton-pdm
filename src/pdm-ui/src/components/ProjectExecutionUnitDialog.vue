<script setup lang="ts">
import { computed, ref } from 'vue'
import { PdmApiError } from '../api'
import { ElMessage } from '../statusMessage'
import type { OrganizationDirectory, ProjectSummary } from '../types'
import DepartmentName from './DepartmentName.vue'

const props = defineProps<{
  projects: ProjectSummary[]
  directory: OrganizationDirectory
  pending?: boolean
  onSave: (id: string, executionUnitId: string) => Promise<ProjectSummary>
}>()
const selected = ref<ProjectSummary>()
const open = ref(false)
const saving = ref(false)
const executionUnitId = ref('')
const busy = computed(() => saving.value || props.pending)
const project = computed(() => props.projects.find(item => item.id === selected.value?.id) ?? selected.value)
const companyUnits = computed(() => props.directory.units
  .filter(unit => unit.organizationId === project.value?.organizationId && unit.kind === 'BusinessDivision' && unit.isActive)
  .sort((left, right) => Number(!left.name.includes('事业部')) - Number(!right.name.includes('事业部'))
    || left.name.localeCompare(right.name, 'zh-CN', { numeric: true, sensitivity: 'base' })))
const assignableUnits = computed(() => companyUnits.value.filter(unit => unit.canManufacture))

function configure(item: ProjectSummary) {
  if (busy.value || item.parentProjectId || !item.canAssignExecutionUnit) return
  selected.value = item
  executionUnitId.value = item.executionUnitId ?? assignableUnits.value[0]?.id ?? ''
  open.value = true
}

async function save() {
  const item = project.value
  if (busy.value || !item) return
  if (!item.canAssignExecutionUnit) return ElMessage.warning('当前账号无权为该项目分配事业部')
  if (!executionUnitId.value) return ElMessage.warning('请选择执行事业部')
  if (!assignableUnits.value.some(unit => unit.id === executionUnitId.value)) return ElMessage.warning('请选择项目所属公司的可分配事业部')
  saving.value = true
  try {
    await props.onSave(item.id, executionUnitId.value)
    open.value = false
    ElMessage.success('执行事业部已分配')
  } catch (cause) {
    ElMessage.error(cause instanceof PdmApiError ? cause.message : '执行事业部分配失败，请刷新后重试。')
  } finally {
    saving.value = false
  }
}

defineExpose({ configure })
</script>

<template>
  <el-dialog v-model="open" :title="`分配执行事业部 · ${project?.code ?? ''}`" width="560px"
    :close-on-click-modal="!busy" :close-on-press-escape="!busy" :show-close="!busy" @closed="selected = undefined">
    <label class="pdm-dialog-field">执行事业部
      <el-select v-model="executionUnitId" aria-label="执行事业部" filterable :disabled="busy" style="width:100%">
        <template #label="{ label }"><DepartmentName :name="label" /></template>
        <el-option v-for="unit in companyUnits" :key="unit.id" :label="unit.name" :value="unit.id" :disabled="!unit.canManufacture"><DepartmentName :name="unit.name" /></el-option>
      </el-select>
    </label>
    <div v-if="assignableUnits.length" class="pdm-execution-unit-options" role="group" aria-label="可分配的事业部">
      <button v-for="unit in assignableUnits" :key="unit.id" type="button" class="pdm-secondary-action pdm-execution-unit-option"
        :aria-pressed="executionUnitId === unit.id" :disabled="busy" :title="unit.name" @click="executionUnitId = unit.id">
        <DepartmentName :name="unit.name" />
      </button>
    </div>
    <p v-else class="pdm-counter-note">当前公司暂无可分配的事业部。</p>
    <p v-if="project?.executionUnitId && project.executionUnitId !== executionUnitId" class="pdm-counter-note">更换事业部会清空项目经理、主设计和子项目设计人员。</p>
    <template #footer><button type="button" class="pdm-secondary-action" :disabled="busy" @click="open = false">取消</button><button type="button" class="pdm-primary-action" data-pdm-primary :disabled="busy || !assignableUnits.length" @click="save">确认分配</button></template>
  </el-dialog>
</template>

<style scoped>
.pdm-execution-unit-options { display: flex; flex-wrap: wrap; gap: var(--pdm-control-gap, 8px); margin: 8px 0; }
.pdm-execution-unit-option[aria-pressed="true"] { outline: 1px solid var(--pdm-theme-accent); outline-offset: -2px; }
</style>
