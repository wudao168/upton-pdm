<script setup lang="ts">
import { computed, nextTick, ref } from 'vue'
import { bomMaterialKey, bomTreatmentFields, splitBomEntryOptions } from '../bomEntryOptions'
import type { BomEntryOptions, BomMaterialRule } from '../bomEntryOptions'

const props = defineProps<{ options: BomEntryOptions; saving: boolean; error: string }>()
const emit = defineEmits<{ save: [options: BomEntryOptions] }>()
const rules = new Map(props.options.materialRules?.map(rule => [bomMaterialKey(rule.material), rule]))
let nextId = 0
function createRow(material = '') {
  const rule = rules.get(bomMaterialKey(material))
  return {
    id: nextId++,
    material,
    surfaceTreatment: [...(rule?.surfaceTreatment ?? [])],
    heatTreatment: [...(rule?.heatTreatment ?? [])],
    note: rule?.note ?? '',
  }
}

const rows = ref(props.options.material.map(createRow))
const text = ref({ surfaceTreatment: props.options.surfaceTreatment.join('\n'), heatTreatment: props.options.heatTreatment.join('\n') })
const treatments = computed(() => ({
  surfaceTreatment: splitBomEntryOptions(text.value.surfaceTreatment),
  heatTreatment: splitBomEntryOptions(text.value.heatTreatment),
}))
const selects = computed(() => ({
  surfaceTreatment: treatments.value.surfaceTreatment.map(value => ({ value, label: value })),
  heatTreatment: treatments.value.heatTreatment.map(value => ({ value, label: value })),
}))
const pageSize = 20
const maximumRows = 300
const page = ref(1)
const pageRows = computed(() => rows.value.slice((page.value - 1) * pageSize, page.value * pageSize))
const table = ref<HTMLTableElement>()
const validationError = ref('')

async function addRow() {
  const row = createRow()
  rows.value.push(row)
  page.value = Math.ceil(rows.value.length / pageSize)
  await nextTick()
  table.value?.querySelector<HTMLInputElement>(`#bom-material-${row.id}`)?.focus()
}

function removeRow(id: number) {
  rows.value = rows.value.filter(row => row.id !== id)
  page.value = Math.min(page.value, Math.max(1, Math.ceil(rows.value.length / pageSize)))
}

function save() {
  validationError.value = ''
  const names = new Set<string>()
  const materialRules: BomMaterialRule[] = []
  for (const row of rows.value) {
    const material = row.material.trim()
    if (!material) {
      validationError.value = '请填写材质名称，或删除空白行。'
      return
    }
    const key = bomMaterialKey(material)
    if (names.has(key)) {
      validationError.value = `材质「${material}」重复，请合并配置。`
      return
    }
    names.add(key)
    materialRules.push({ material, note: row.note, surfaceTreatment: row.surfaceTreatment, heatTreatment: row.heatTreatment })
  }
  emit('save', { revision: props.options.revision, material: materialRules.map(rule => rule.material), materialRules, ...treatments.value })
}
</script>

<template>
  <form id="bom-entry-options-form" class="bom-entry-options" @submit.prevent="save">
    <section aria-labelledby="bom-material-settings-title">
      <div class="bom-entry-options__header">
        <strong id="bom-material-settings-title">材质</strong>
        <button type="button" data-pdm-primary :disabled="saving || rows.length >= maximumRows" @click="addRow">新增材质</button>
      </div>
      <p class="bom-entry-options__help">处理方式可多选，留空时提供该类的全部候选项。</p>
      <div class="pdm-table-scroll bom-entry-options__table">
        <table ref="table" class="pdm-edit-table" aria-label="材质列表">
          <thead>
            <tr><th scope="col">材质</th><th scope="col">适用表面处理</th><th scope="col">适用热处理</th><th scope="col">备注</th><th scope="col">操作</th></tr>
          </thead>
          <tbody>
            <tr v-for="(row, index) in pageRows" :key="row.id">
              <td>
                <input :id="'bom-material-' + row.id" v-model="row.material" class="pdm-table-input" :aria-label="'材质名称 ' + ((page - 1) * pageSize + index + 1)" maxlength="100" :disabled="saving">
              </td>
              <td v-for="field in bomTreatmentFields" :key="field.key">
                <el-select-v2 class="bom-entry-options__select" v-model="row[field.key]" :options="selects[field.key]" :aria-label="'适用' + field.label"
                  popper-class="bom-entry-options__dropdown" size="small" multiple filterable
                  placeholder="全部候选" no-data-text="请先在下方添加候选项" :disabled="saving">
                  <template #default="{ item }">
                    <span class="bom-entry-options__choice">
                      <!-- 选择状态和键盘交互由下拉项统一管理。 -->
                      <input type="checkbox" :checked="row[field.key].includes(item.value)" tabindex="-1" aria-hidden="true">
                      <span :title="item.label">{{ item.label }}</span>
                    </span>
                  </template>
                  <template #label="{ label }"><span :title="label">{{ label }}</span></template>
                </el-select-v2>
              </td>
              <td><textarea v-model="row.note" rows="1" maxlength="500" aria-label="材质备注" :disabled="saving"></textarea></td>
              <td><button type="button" class="pdm-danger-action" :disabled="saving" aria-label="删除材质" @click="removeRow(row.id)">删除</button></td>
            </tr>
            <tr v-if="!rows.length"><td colspan="5">暂无材质</td></tr>
          </tbody>
        </table>
      </div>
      <el-pagination v-if="rows.length > pageSize" v-model:current-page="page" :total="rows.length" :page-size="pageSize"
        :disabled="saving" layout="total, prev, pager, next" size="small" aria-label="材质列表分页" />
    </section>
    <div class="bom-entry-options__treatments">
      <label v-for="field in bomTreatmentFields" :key="field.key" class="bom-entry-options__field">
        <span>{{ field.label }}</span>
        <textarea v-model="text[field.key]" rows="4" placeholder="每行一项" :disabled="saving"></textarea>
      </label>
    </div>
    <p v-if="validationError || error" role="alert">{{ validationError || error }}</p>
  </form>
</template>

<style scoped>
.bom-entry-options, .bom-entry-options__field { display: grid; gap: 12px; min-width: 0; }
.bom-entry-options__treatments {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 240px), 1fr));
  align-items: start;
  gap: 12px;
}
.bom-entry-options__field { gap: 4px; }
.bom-entry-options__header { display: flex; align-items: center; justify-content: space-between; gap: 8px; }
.bom-entry-options__help { margin: 4px 0 8px; color: var(--pdm-text-secondary); }
.bom-entry-options__table { overflow: auto; max-height: 360px; }
.bom-entry-options__table table { width: 100%; min-width: 560px; table-layout: fixed; }
.bom-entry-options__table th:last-child { width: 56px; }
.bom-entry-options__table :is(th, td) { text-align: center; vertical-align: middle; }
.bom-entry-options__table :is(input.pdm-table-input, .bom-entry-options__select) { width: 100%; min-width: 0; }
.bom-entry-options__table :is(input.pdm-table-input, textarea) { text-align: center; }
@layer pdm-button-sizing {
  /* 已选项目逐行显示，表格内的普通单行控件仍沿用紧凑高度。 */
  :root body table .bom-entry-options__select:has(.el-tag),
  :root body table .bom-entry-options__select :deep(.el-select__wrapper:has(.el-tag)) {
    height: auto !important;
    max-height: none !important;
  }
  :root body table .bom-entry-options__select :deep(.el-select__wrapper:has(.el-tag)) {
    padding-block: 3px !important;
  }
}
.bom-entry-options__select :deep(.el-select__wrapper) { min-width: 0; }
.bom-entry-options__select :deep(.el-select__selection) {
  min-width: 0;
  margin-inline: 0;
  flex-direction: column;
  flex-wrap: nowrap;
  align-items: stretch;
  gap: 3px;
  text-align: center;
}
.bom-entry-options__select :deep(.el-select__selected-item) { min-width: 0; justify-content: center; }
.bom-entry-options__select :deep(.el-select__input) { max-width: 100%; text-align: center; }
.bom-entry-options__select :deep(.el-select__selected-item > .el-tag) {
  min-width: 0;
  min-height: 20px;
  height: auto;
  max-width: 100% !important;
}
.bom-entry-options__select :deep(.el-select__tags-text) {
  padding-block: 2px;
  white-space: normal;
  overflow-wrap: anywhere;
}
.bom-entry-options__select :deep(.el-tag .el-tag__close) { flex: 0 0 auto; }
/* SelectV2 的下拉面板挂载到表格外。 */
:global(.bom-entry-options__dropdown .el-select-dropdown__item.is-selected::after) { display: none; }
:global(.bom-entry-options__dropdown .el-select-dropdown__item) { padding-inline: 10px; }
.bom-entry-options__choice { display: flex; height: 100%; align-items: center; gap: 6px; min-width: 0; }
.bom-entry-options__choice input {
  flex: 0 0 auto;
  width: 14px;
  height: 14px;
  margin: 0;
  pointer-events: none;
}
.bom-entry-options__choice span { overflow: hidden; text-overflow: ellipsis; }
.bom-entry-options textarea {
  display: block;
  box-sizing: border-box;
  width: 100%;
  min-height: 24px;
  max-width: 100%;
  resize: vertical;
  padding: 4px 6px;
  border: 1px solid var(--pdm-container-border, var(--pdm-border));
  border-radius: 8px;
  color: inherit;
  background: var(--pdm-surface);
  font: inherit;
}
.bom-entry-options [role="alert"] { margin: 0; color: var(--pdm-danger); }
</style>
