<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import {
  configurationFromBom, copyConfiguration, remainingSets, validateConfigurations,
  type BomSetConfigurationInput, type BomSetConfigurationSheet, type BomSetPreview, type BomSetRequest,
} from '../bomSetConfigurations'
import { historicalRestriction } from '../historicalBomRestrictions'
import { createClientUuid } from '../clientId'
import { vQuantity } from '../quantityInput'
import { requiresWholeQuantity, u9UnitName } from '../u9Units'
import { userErrorMessage } from '../userErrorMessage'
import SearchField from './SearchField.vue'
import BomSetReleaseTable from './BomSetReleaseTable.vue'
import { hasReviewQuantity } from '../bomQuantities'

const props = defineProps<{
  mode: 'edit' | 'release'
  canRelease: boolean
  sheet: BomSetConfigurationSheet
  readonly?: boolean
  pending?: boolean
  error?: string
  preview?: BomSetPreview | null
}>()
const emit = defineEmits<{
  close: []
  mode: [mode: 'edit' | 'release']
  save: [value: BomSetConfigurationInput]
  preview: [value: BomSetRequest]
  release: [value: BomSetRequest]
}>()

const releaseMode = computed(() => props.mode === 'release')
const publishing = computed(() => releaseMode.value && props.canRelease)
const editable = computed(() => !releaseMode.value && !props.readonly && !props.pending)
const readConfigurations = () => props.sheet.configurations.length
  ? props.sheet.configurations.map(copyConfiguration)
  : [configurationFromBom(props.sheet.availableItems, '标准配置', props.sheet.demandSets)]
const configurations = ref(readConfigurations())
const firstAvailable = releaseMode.value ? configurations.value.find(remainingSets) : undefined
const activeId = ref((firstAvailable ?? configurations.value[0]).id)
const active = computed(() => configurations.value.find(config => config.id === activeId.value)!)
const allocated = computed(() => configurations.value.reduce((sum, config) => sum + Number(config.sets), 0))
const available = computed(() => new Map(props.sheet.availableItems.flatMap(item => item.id ? [[item.id, item] as const] : [])))
const validation = computed(() => validateConfigurations(configurations.value, props.sheet.demandSets, available.value,
  releaseMode.value ? activeId.value : undefined))
const configVersion = computed(() => props.sheet.revision ? 'V' + String(props.sheet.revision).padStart(2, '0') : '初始配置')
const keyword = ref('')
const updating = ref(false)
const selectedUpdates = ref(new Set<string>())
const selectedItems = computed(() => new Map(active.value.items.map(line => [line.bomItemId, line])))
const page = ref(1)
const pageSize = 50
const table = ref<HTMLDivElement>()
const requestedSets = ref<number | ''>(remainingSets(active.value) ? 1 : '')
const displayedSets = computed(() => publishing.value ? requestedSets.value : active.value.sets)
const request = ref<BomSetRequest>()
const preview = computed(() => publishing.value && request.value && !props.pending && props.preview?.previewKey ? props.preview : undefined)
const canProceed = computed(() => !!preview.value?.rows.length && !preview.value.rows.some(hasReviewQuantity))
const changedSource = computed(() => props.sheet.bomChanged ? 'BOM 或需求套数已变化，请核对并保存单套配置后再按套发布。' : '')
const releaseIssue = computed(() => {
  if (props.sheet.availableItems.some(row => row.sourceQuantityState?.history))
    return '本类含按原始总量维护的历史明细，请按物料发布变更，不可按套换算。'
  if (changedSource.value) return changedSource.value
  if (!remainingSets(active.value)) return '此配置的套数已全部发布。'
  if (!requestedSets.value || !Number.isInteger(requestedSets.value) || requestedSets.value < 1 || requestedSets.value > remainingSets(active.value))
    return `本次发布可填写 1 至 ${remainingSets(active.value)} 套。`
  return ''
})
const problem = computed(() => {
  if (props.error) return userErrorMessage(props.error)
  if (updating.value) return ''
  return validation.value || (publishing.value ? releaseIssue.value : changedSource.value)
})

// 从单套配置返回时使用最新保存值，丢弃取消的编辑和旧的抵扣预览。
watch([releaseMode, () => props.sheet], () => {
  request.value = undefined
  updating.value = false
  selectedUpdates.value.clear()
  keyword.value = ''
  page.value = 1
  if (!releaseMode.value) return
  configurations.value = readConfigurations()
  const current = configurations.value.find(config => config.id === activeId.value && remainingSets(config))
  activeId.value = (current ?? configurations.value.find(remainingSets) ?? configurations.value[0]).id
  requestedSets.value = remainingSets(active.value) ? 1 : ''
})
watch(activeId, () => {
  keyword.value = ''
  requestedSets.value = remainingSets(active.value) ? 1 : ''
  request.value = undefined
})
watch([requestedSets, publishing], () => { request.value = undefined })
watch([keyword, activeId, updating, preview], () => { page.value = 1 })
watch([page, keyword, activeId, updating, preview], () => {
  if (table.value) table.value.scrollTop = 0
})

// 以实例标识对应原始行，同一料号在不同部件下的用量可以独立配置。
const rows = computed(() => {
  const ids = new Set([...available.value.keys(), ...selectedItems.value.keys()])
  return Array.from(ids, id => {
    const item = available.value.get(id)
    const line = selectedItems.value.get(id)
    const code = item?.drawingNumber ?? line?.drawingNumber
    const name = item?.name ?? line?.name
    const unit = item?.unit ?? line?.unit ?? ''
    let difference = ''
    if (!item) difference = '已移除'
    else if (!line) difference = '未纳入'
    else if (item.quantity !== line.quantity) difference = '用量不同'
    const specification = item?.specification ?? line?.specification
    const brand = item?.brand ?? line?.brand
    const previous = item && line && props.sheet.bomChanged
      ? (['drawingNumber', 'name', 'specification', 'brand', 'unit'] as const)
          .filter(field => line[field] && item[field] !== line[field]).map(field => line[field]).join(' · ')
      : ''
    return { id, item, line, code, name, unit, specification, brand, difference, previous, label: code || name || '未命名物料' }
  })
})
const differences = computed(() => rows.value.filter(row => row.difference))
const visible = computed(() => {
  const query = keyword.value.trim().toUpperCase()
  const source = updating.value ? differences.value : rows.value
  return source.filter(row => (!releaseMode.value || row.line) && (!query || [row.code, row.name, row.specification, row.brand]
    .some(text => text?.toUpperCase().includes(query))))
})
const total = computed(() => visible.value.length)
const offset = computed(() => (page.value - 1) * pageSize)
const pageRows = computed(() => visible.value.slice(offset.value, offset.value + pageSize))
const selectable = computed(() => visible.value.filter(row => updating.value || row.item))
const selectedCount = computed(() => selectable.value.filter(row => updating.value ? selectedUpdates.value.has(row.id) : row.line).length)
watch(total, count => { page.value = Math.min(page.value, Math.max(1, Math.ceil(count / pageSize))) })

function addConfiguration(copy: boolean) {
  const prefix = copy ? active.value.name.slice(0, 90) + ' 副本' : '新配置'
  let name = prefix
  let index = 2
  while (configurations.value.some(config => config.name === name)) name = `${prefix} ${index++}`
  const sets = Math.max(1, props.sheet.demandSets - allocated.value)
  const config = copy
    ? { ...copyConfiguration(active.value), id: createClientUuid(), name, sets, publishedSets: 0 }
    : configurationFromBom(props.sheet.availableItems, name, sets)
  configurations.value.push(config)
  activeId.value = config.id
}

function removeConfiguration() {
  if (configurations.value.length < 2 || active.value.publishedSets) return
  const removing = activeId.value
  activeId.value = configurations.value.find(config => config.id !== removing)!.id
  configurations.value = configurations.value.filter(config => config.id !== removing)
}

function toggle(ids: string[], checked: boolean) {
  if (updating.value) {
    for (const id of ids) {
      if (checked) selectedUpdates.value.add(id)
      else selectedUpdates.value.delete(id)
    }
    return
  }
  const items = new Map(selectedItems.value)
  for (const id of ids) {
    const source = available.value.get(id)
    if (!checked) items.delete(id)
    else if (source && !items.has(id)) items.set(id, { bomItemId: id, quantity: source.quantity })
  }
  active.value.items = [...items.values()]
}

function previewUpdate() {
  keyword.value = ''
  // 手工调整的数量和主动排除的物料，需单独勾选才能由 BOM 覆盖。
  selectedUpdates.value = new Set(differences.value
    .filter(row => !row.item || (row.line && row.line.quantity === row.line.bomQuantity))
    .map(row => row.id))
  updating.value = true
}
function applyUpdate() {
  const items = new Map(selectedItems.value)
  for (const id of selectedUpdates.value) {
    const source = available.value.get(id)
    if (source) items.set(id, { bomItemId: id, quantity: source.quantity, bomQuantity: source.quantity })
    else items.delete(id)
  }
  active.value.items = [...items.values()]
  updating.value = false
  keyword.value = ''
}
function save() {
  if (!editable.value || updating.value || validation.value) return
  const { revision, demandSets, bomFingerprint } = props.sheet
  emit('save', {
    revision, demandSets, bomFingerprint,
    configurations: configurations.value.map(config => ({
      id: config.id, name: config.name.trim(), sets: config.sets,
      items: config.items.map(({ bomItemId, quantity }) => ({ bomItemId, quantity })),
    })),
  })
}
function previewCredit() {
  if (!publishing.value || props.pending || validation.value || releaseIssue.value || !requestedSets.value) return
  const { revision, bomFingerprint } = props.sheet
  request.value = { configurationId: active.value.id, revision, bomFingerprint, sets: requestedSets.value }
  emit('preview', { ...request.value })
}
function release() {
  if (!publishing.value || props.pending || !request.value || !preview.value || !canProceed.value || problem.value) return
  emit('release', { ...request.value, previewKey: preview.value.previewKey })
}
</script>

<template>
  <el-drawer :model-value="true" append-to-body size="min(1100px, 96vw)" :title="releaseMode ? (canRelease ? '按套发布' : '按套设置') : '单套配置'"
    :close-on-click-modal="false" :close-on-press-escape="!pending" :show-close="!pending" @close="emit('close')">
    <section class="set-config" :aria-busy="pending">
      <div class="set-toolbar">
        <slot v-if="releaseMode" name="demand" />
        <strong v-else>需求 {{ sheet.demandSets }} 套</strong>
        <button v-if="releaseMode" type="button" class="pdm-secondary-action" :disabled="pending"
          @click="emit('mode', 'edit')">单套配置</button>
        <span v-if="!releaseMode">已分配 {{ allocated }} 套</span>
        <span class="version">{{ configVersion }}</span>
        <div v-if="!readonly && !releaseMode && !updating" class="actions">
          <button type="button" class="pdm-primary-action" :disabled="pending" @click="addConfiguration(false)">新增配置</button>
          <button type="button" class="pdm-secondary-action" :disabled="pending" @click="addConfiguration(true)">复制配置</button>
          <button type="button" class="pdm-danger-action" :disabled="pending || configurations.length < 2 || !!active.publishedSets"
            :title="active.publishedSets ? '已按套发布的配置须保留' : ''" @click="removeConfiguration">移除配置</button>
        </div>
      </div>
      <nav class="pdm-tabs" aria-label="选择单套配置">
        <button v-for="config in configurations" :key="config.id" type="button" :aria-pressed="activeId === config.id"
          :class="{ 'is-active': activeId === config.id }" :disabled="updating || pending" @click="activeId = config.id">
          {{ config.name || '待命名' }} · {{ config.sets }} 套
        </button>
      </nav>
      <div v-if="publishing" class="set-toolbar">
        <span>已按套发布 {{ active.publishedSets ?? 0 }} 套</span>
        <span>剩余 {{ remainingSets(active) }} 套</span>
        <label>本次发布
          <input v-model.number="requestedSets" v-quantity="true" aria-label="本次发布套数" type="number" min="1"
            :max="remainingSets(active)" :disabled="pending || !remainingSets(active)"> 套
        </label>
        <button type="button" class="pdm-secondary-action" :disabled="pending || !!releaseIssue || !!validation"
          @click="previewCredit">{{ pending ? '核对中…' : '预览抵扣' }}</button>
      </div>
      <div v-else-if="updating" class="set-toolbar">
        <strong>从 BOM 更新 · {{ active.name }}</strong>
        <span>勾选要应用的差异，保存后生效。</span>
        <span>已选 {{ selectedUpdates.size }} 项</span>
      </div>
      <div v-else-if="!releaseMode && !readonly" class="set-toolbar">
        <label>配置名称<input v-model="active.name" type="text" maxlength="100" aria-label="配置名称" :disabled="pending"></label>
        <label>需求套数
          <input v-model.number="active.sets" v-quantity="true" type="number" aria-label="配置需求套数"
            :min="active.publishedSets || 1" :max="sheet.demandSets" :disabled="pending"> 套
        </label>
        <span v-if="active.publishedSets">已按套发布 {{ active.publishedSets }} 套</span>
        <button type="button" class="pdm-secondary-action" :disabled="pending || !differences.length"
          :title="differences.length ? '预览并选择要更新的内容' : '与当前 BOM 一致'" @click="previewUpdate">从 BOM 更新</button>
      </div>
      <p v-if="problem" class="problem" role="alert">{{ problem }}</p>
      <BomSetReleaseTable v-if="preview" :rows="preview.rows" />
      <template v-else>
        <div class="set-toolbar">
          <strong>{{ updating ? '差异预览' : '配置明细' }}</strong>
          <span v-if="!updating">已纳入 {{ active.items.length }} 项</span>
          <SearchField :show-action="false" class="search">
            <input v-model="keyword" type="search" placeholder="料号 / 名称 / 型号 / 品牌" aria-label="筛选配置物料">
          </SearchField>
        </div>
        <div ref="table" class="pdm-table-scroll">
          <table class="pdm-edit-table" data-pdm-min-width="920" data-pdm-column-layout="custom"
            :aria-label="updating ? '配置更新差异' : '单套配置物料'">
            <colgroup>
              <col v-if="!releaseMode" style="width: 68px">
              <col style="width: 50px"><col style="width: 13%"><col><col style="width: 17%">
              <col style="width: 10%"><col style="width: 52px">
              <col style="width: 85px"><col style="width: 100px"><col style="width: 88px">
            </colgroup>
            <thead>
              <tr>
                <th v-if="!releaseMode">
                  <input v-if="!readonly" type="checkbox" aria-label="全选筛选结果" :disabled="pending || !selectable.length"
                    :checked="!!selectable.length && selectedCount === selectable.length"
                    :indeterminate="selectedCount > 0 && selectedCount < selectable.length"
                    @change="toggle(selectable.map(row => row.id), ($event.target as HTMLInputElement).checked)">
                  {{ updating ? '应用' : '纳入' }}
                </th>
                <th>序号</th><th>物料编码</th><th>物料名称</th><th>型号</th><th>品牌</th><th>单位</th>
                <th>{{ updating ? '当前配置' : 'BOM 数量' }}</th>
                <th>{{ updating ? '更新后' : '单套数量' }}</th>
                <th>{{ updating ? '差异' : publishing ? '本批需求' : '合计' }}</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="row in pageRows" :key="row.id" :class="{ missing: !row.item }">
                <td v-if="!releaseMode">
                  <input type="checkbox" :aria-label="(updating ? '应用更新 ' : '纳入 ') + row.label" :disabled="!editable"
                    :checked="updating ? selectedUpdates.has(row.id) : !!row.line"
                    @change="toggle([row.id], ($event.target as HTMLInputElement).checked)">
                </td>
                <td :title="row.item?.sourceInstancePath">{{ row.item?.sequence ?? '—' }}</td>
                <td>{{ row.code || '—' }}</td>
                <td>{{ row.name || '—' }}<small v-if="row.item?.sourceQuantityState?.history" class="previous">{{ historicalRestriction(row.item) || '历史基线' }} · 按原始总量</small><small v-if="row.previous" class="previous">原值 {{ row.previous }}</small></td>
                <td>{{ row.specification || '—' }}</td><td>{{ row.brand || '—' }}</td>
                <td>{{ u9UnitName(row.unit) || '—' }}</td>
                <template v-if="updating">
                  <td>{{ row.line?.quantity ?? '—' }}</td><td>{{ row.item?.quantity ?? '—' }}</td>
                  <td>{{ row.difference }}</td>
                </template>
                <template v-else>
                  <td>{{ row.item?.quantity ?? '已移除' }}</td>
                  <td>
                    <input v-if="!readonly && !releaseMode && row.item && row.line" v-model.number="row.line.quantity"
                      v-quantity="requiresWholeQuantity(row.unit)" class="pdm-table-input" type="number"
                      :aria-label="'单套数量 ' + row.label" :disabled="pending" min="0.0001">
                    <span v-else>{{ row.line?.quantity ?? '—' }}</span>
                  </td>
                  <td>{{ row.item?.sourceQuantityState?.history ? row.item.quantity : row.line && displayedSets ? Number((row.line.quantity * displayedSets).toFixed(4)) : '—' }}</td>
                </template>
              </tr>
              <tr v-if="!total"><td :colspan="releaseMode ? 9 : 10">{{ keyword ? '没有匹配的物料' : '暂无物料' }}</td></tr>
            </tbody>
          </table>
        </div>
        <el-pagination v-if="total > pageSize" v-model:current-page="page" :total="total" :page-size="pageSize"
          layout="total, prev, pager, next" size="small" aria-label="单套物料分页" />
      </template>
    </section>
    <template #footer>
      <template v-if="updating">
        <button type="button" class="pdm-secondary-action" @click="updating = false">取消更新</button>
        <button type="button" class="pdm-primary-action" :disabled="!selectedUpdates.size || pending" @click="applyUpdate">应用更新</button>
      </template>
      <template v-else>
        <button v-if="releaseMode" type="button" class="pdm-danger-action" :disabled="pending" @click="emit('close')">关闭</button>
        <button v-else type="button" class="pdm-secondary-action" :disabled="pending" @click="emit('mode', 'release')">返回</button>
        <button v-if="publishing" type="button" class="pdm-primary-action" :disabled="!canProceed || !!problem || pending" @click="release">下一步</button>
        <button v-if="!releaseMode && !readonly" type="button" class="pdm-primary-action" :disabled="pending || !!validation" @click="save">保存</button>
      </template>
    </template>
  </el-drawer>
</template>

<style scoped>
.set-config {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 320px;
  min-width: 0;
  gap: 10px;
  color: var(--pdm-text);
  font-size: var(--pdm-font-size-body);
}
.set-config .pdm-tabs { flex-shrink: 0; overflow-x: auto; }
.set-config .pdm-tabs button { flex: none; white-space: nowrap; }
.set-toolbar, .actions, .set-toolbar label {
  display: flex;
  flex-wrap: wrap;
  flex-shrink: 0;
  gap: 8px;
  align-items: center;
}
.set-toolbar { column-gap: 16px; }
.actions, .search { margin-left: auto; }
.set-config .search { --pdm-search-width: 230px; }
.set-toolbar label { gap: 5px; }
.set-config .version { color: var(--pdm-muted); }
.set-config strong, .set-config th { font-size: var(--pdm-font-size-heading); }
.set-config .problem { margin: 0; }
.set-config .problem, .set-config .missing { color: var(--pdm-danger); }
.set-config table { width: 100%; min-width: 920px; table-layout: fixed; }
.set-config thead { position: sticky; top: 0; z-index: 1; background: var(--pdm-table-header); }
.set-config th { white-space: nowrap; }
.set-config td { overflow-wrap: anywhere; text-align: center; }
.set-config .previous { display: block; color: var(--pdm-orange); font-size: var(--pdm-font-size-caption); }
.set-config input:is([type=number], [type=text]) {
  box-sizing: border-box;
  height: 28px;
  padding-inline: 8px;
  border: 1px solid var(--pdm-container-border, var(--pdm-border));
  border-radius: 999px;
  background: var(--pdm-surface);
  font: inherit;
  color: inherit;
}
.set-config input[type=number] { width: 82px; text-align: center; appearance: textfield; }
.set-config input::-webkit-inner-spin-button { appearance: none; }
.set-config td input[type=number] { height: 24px; max-width: 100%; }
.set-config input:is([type=number], [type=text]):is(:hover, :focus) { border-color: var(--pdm-theme-accent); }
.set-config input:disabled { cursor: not-allowed; }
</style>
