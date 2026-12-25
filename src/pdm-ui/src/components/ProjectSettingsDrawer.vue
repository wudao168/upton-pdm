<script setup lang="ts">
import { compareProjectsDescending } from '../projectOrder'
import PersonName from './PersonName.vue'
import PanelActions from './PanelActions.vue'
import ProjectDingTalkBinding from './ProjectDingTalkBinding.vue'
import ProjectWorkControlPanel from './ProjectWorkControlPanel.vue'
import { ElMessage } from '../statusMessage'
import { ElMessageBox } from 'element-plus'
import { computed, reactive, ref, watch } from 'vue'
import type { ProjectContentResetReadiness, ProjectContentResetSnapshotSummary, ProjectCopyOptionsInput, ProjectCopyPlannedOutsideRow, ProjectCopyPreview, ProjectCopyResult, ProjectSummary } from '../types'
import { getProjectContentResetReadiness, resetProjectContent, restoreProjectContent } from '../api'
import { vQuantity } from '../quantityInput'
import { requiresWholeQuantity, u9UnitName } from '../u9Units'
import { useUserDisplayName } from '../userDisplay'

const props = defineProps<{
  modelValue: boolean
  project: ProjectSummary
  projects: ProjectSummary[]
  token?: string
  canCopyContent: boolean
  canResetContent?: boolean
  pending: boolean
  onPreviewProjectCopy?: (projectId: string, input: ProjectCopyOptionsInput) => Promise<ProjectCopyPreview>
  onCopyProjectContent?: (projectId: string, input: ProjectCopyOptionsInput) => Promise<ProjectCopyResult>
  onContentResetComplete?: () => Promise<unknown>
}>()

const emit = defineEmits<{ 'update:modelValue': [value: boolean] }>()
const displayUserName = useUserDisplayName()
const copyPreview = ref<ProjectCopyPreview | null>(null)
const copyPreviewPending = ref(false)
const copyConfirmPending = ref(false)
const copyReviewQuantities = ref<Record<string, number | ''>>({})
let copyPreviewRequest = 0
const copyBomKindLabels = { Standard: '标准件', NonStandard: '非标件', Electrical: '电气件', Unclassified: '待分类', Virtual: '虚拟件', ComponentDrawing: '部件图', Mechanical: '机械件' }
const copyInput = reactive<ProjectCopyOptionsInput>({
  sourceProjectId: '', copyModels: true, copyDrawings: true, copyBom: true, copyValidationItems: true, folderIds: null,
})
const resetReadiness = ref<ProjectContentResetReadiness | null>(null)
const resetPending = ref(false)
let resetRequest = 0
const includeChildren = ref(false)
const resetReason = ref('')
const resetConfirmation = ref('')
const forceReset = ref(false)
type SettingsTab = 'copy' | 'reset' | 'dingtalk' | 'work-control'
const activeSettingsTab = ref<SettingsTab>('dingtalk')
const canControlWork = computed(() => Boolean(props.token && props.project.effectiveProjectPermissions?.includes('project.plan.stage')))

const copySourceProjects = computed(() => props.projects
  .filter(item => item.id !== props.project.id && item.canReadContent)
  .sort(compareProjectsDescending))
const plannedOutsideRows = computed(() => copyInput.copyBom ? copyPreview.value?.plannedOutsideRows ?? [] : [])
const copyReviewRows = computed(() => plannedOutsideRows.value.filter(row => row.requiresReview))
const pendingCopyReviews = computed(() => copyReviewRows.value.filter(row => !validCopyQuantity(row)).length)
const canConfirmCopy = computed(() => !props.pending && !copyPreviewPending.value && !copyConfirmPending.value
  && copyPreview.value?.canExecute && (!copyReviewRows.value.length || (!!copyPreview.value.plannedOutsideReviewToken && !pendingCopyReviews.value)))

function resetCopy() {
  copyPreviewRequest++
  copyPreview.value = null
  copyPreviewPending.value = false
  copyReviewQuantities.value = {}
  copyInput.sourceProjectId = ''
  copyInput.copyModels = true
  copyInput.copyDrawings = true
  copyInput.copyBom = true
  copyInput.copyValidationItems = true
  copyInput.folderIds = null
}

function resetDangerForm() {
  resetRequest++
  resetReadiness.value = null
  resetPending.value = false
  includeChildren.value = false
  resetReason.value = ''
  resetConfirmation.value = ''
  forceReset.value = false
}

function resetSettingsTab() {
  activeSettingsTab.value = 'dingtalk'
}

function selectSettingsTab(tab: SettingsTab) {
  activeSettingsTab.value = tab
  if (tab === 'reset' && props.canResetContent && !resetReadiness.value) void refreshResetReadiness()
}

watch(() => props.modelValue, open => { if (open) { resetCopy(); resetDangerForm(); resetSettingsTab() } }, { immediate: true })
watch(() => props.project.id, () => { resetCopy(); resetDangerForm(); resetSettingsTab() })

function closeSettings() {
  emit('update:modelValue', false)
}

function formatCopyBytes(value: number) {
  if (value < 1024) return `${value} B`
  if (value < 1024 * 1024) return `${(value / 1024).toFixed(1)} KB`
  if (value < 1024 * 1024 * 1024) return `${(value / 1024 / 1024).toFixed(1)} MB`
  return `${(value / 1024 / 1024 / 1024).toFixed(2)} GB`
}

function copyQuantityText(quantity: number | null, unitCode: string) {
  return quantity == null ? '待核对' : `${quantity}${unitCode ? ` ${u9UnitName(unitCode)}` : ''}`
}

function copyRowLocation(row: ProjectCopyPlannedOutsideRow) {
  return row.bomKind && row.sequence != null ? `${copyBomKindLabels[row.bomKind]} · 序号 ${row.sequence}` : ''
}

function validCopyQuantity(row: ProjectCopyPlannedOutsideRow) {
  const quantity = copyReviewQuantities.value[row.sourceBomItemId]
  return typeof quantity === 'number' && quantity >= 0 && quantity < 100_000_000_000_000
    && (requiresWholeQuantity(row.unitCode) ? Number.isInteger(quantity) : Number(quantity.toFixed(4)) === quantity)
}

async function refreshCopyPreview(resetFolders = false) {
  const request = ++copyPreviewRequest
  if (resetFolders) {
    copyPreview.value = null
    copyReviewQuantities.value = {}
    copyInput.folderIds = null
  }
  if (!copyInput.sourceProjectId || !props.onPreviewProjectCopy) {
    copyPreview.value = null
    copyPreviewPending.value = false
    return
  }
  const folderIds = copyInput.folderIds === null ? null : [...copyInput.folderIds]
  copyPreviewPending.value = true
  try {
    const preview = await props.onPreviewProjectCopy(props.project.id, {
      ...copyInput,
      folderIds,
    })
    if (request !== copyPreviewRequest) return
    if (preview.plannedOutsideReviewToken !== copyPreview.value?.plannedOutsideReviewToken) copyReviewQuantities.value = {}
    copyPreview.value = preview
    if (folderIds === null) copyInput.folderIds = preview.folders.filter(folder => folder.defaultSelected).map(folder => folder.id)
  } catch (error) {
    if (request !== copyPreviewRequest) return
    copyPreview.value = null
    copyReviewQuantities.value = {}
    ElMessage.error(error instanceof Error ? error.message : '复制范围预检失败')
  } finally {
    if (request === copyPreviewRequest) copyPreviewPending.value = false
  }
}

async function executeProjectCopy() {
  if (!canConfirmCopy.value || !copyInput.sourceProjectId || !props.onCopyProjectContent) return
  const targetId = props.project.id
  const request = copyPreviewRequest
  const input: ProjectCopyOptionsInput = { ...copyInput, folderIds: [...(copyInput.folderIds ?? [])] }
  const design = copyPreview.value
  if (design?.designReviewToken) input.designReviewToken = design.designReviewToken
  if (copyReviewRows.value.length) {
    input.plannedOutsideReviewToken = copyPreview.value?.plannedOutsideReviewToken
    input.plannedOutsideConfirmations = copyReviewRows.value.map(row => ({
      sourceBomItemId: row.sourceBomItemId,
      quantity: Number(copyReviewQuantities.value[row.sourceBomItemId]),
    }))
  }
  const source = props.projects.find(item => item.id === input.sourceProjectId)
  const basis = design?.designSources?.length ? '\n\n复制依据\n' + design.designSources.join('\n') : ''
  const bomNote = plannedOutsideRows.value.length ? '\n\nBOM 按设计用量和你已核对的数量复制。' : ''
  copyConfirmPending.value = true
  try {
    await ElMessageBox.confirm(
      `确认将“${source?.code ?? '源项目'}”的所选内容复制到已创建项目“${props.project.code}”吗？\n\n新图档将获得新的受控身份并从 W1 开始；不会覆盖目标已有内容。验证计划只复制检查项目，不复制附件、审批、执行记录和结果。${basis}${bomNote}`,
      '确认复制项目内容',
      { type: 'warning', confirmButtonText: design?.requiresDesignConfirmation ? '确认采用最新正式版并复制' : '确认复制', cancelButtonText: '取消' },
    )
    if (request !== copyPreviewRequest || !props.modelValue) return
    const result = await props.onCopyProjectContent(targetId, input)
    closeSettings()
    ElMessage.success(`复制完成：图档 ${result.documentCount}，BOM ${result.bomItemCount}，验证检查项 ${result.validationItemCount}，项目文件 ${result.projectFileCount}`)
  } catch (error) {
    if (error === 'cancel' || error === 'close') return
    ElMessage.error(error instanceof Error ? error.message : '项目内容复制失败')
  } finally {
    copyConfirmPending.value = false
  }
}

async function refreshResetReadiness() {
  const request = ++resetRequest
  resetReadiness.value = null
  resetPending.value = true
  forceReset.value = false
  try {
    const result = await getProjectContentResetReadiness(props.project.id, includeChildren.value, props.token ?? '')
    if (request === resetRequest) resetReadiness.value = result
  } catch (error) {
    if (request !== resetRequest) return
    ElMessage.error(error instanceof Error ? error.message : '项目内容检查失败')
  } finally {
    if (request === resetRequest) resetPending.value = false
  }
}

function formatSettingsDate(value: string) {
  return new Date(value).toLocaleString('zh-CN', { hour12: false })
}

async function executeProjectReset() {
  const request = resetRequest
  if (!(resetReadiness.value?.canReset || (resetReadiness.value?.canForceReset && forceReset.value)) || !resetReason.value.trim() || resetConfirmation.value.trim().toLocaleLowerCase() !== props.project.code.toLocaleLowerCase()) return
  try {
    await ElMessageBox.confirm(
      `确认${forceReset.value ? '强制' : ''}重置“${props.project.code}”的项目内容？\n\n${forceReset.value ? '系统将释放图档编辑权限，中断项目内进行中的审核、发布审批和 CAD 写回。未存档的客户端修改不会进入快照。\n\n' : ''}系统将保留项目基本信息和人员分配，清空所列业务内容，并创建可恢复30天的整项快照。该操作不能通过刷新页面撤销。`,
      `确认${forceReset.value ? '强制' : ''}重置项目内容`,
      { type: 'error', confirmButtonText: forceReset.value ? '确认强制重置' : '确认重置', cancelButtonText: '取消' },
    )
    if (request !== resetRequest || !props.modelValue || !props.canResetContent) return
    resetPending.value = true
    await resetProjectContent(props.project.id, includeChildren.value, resetReason.value.trim(), resetConfirmation.value.trim(), props.token ?? '', forceReset.value)
    await props.onContentResetComplete?.()
    resetReason.value = ''
    resetConfirmation.value = ''
    await refreshResetReadiness()
    ElMessage.success('项目内容已重置，整项快照将在30天内保留')
  } catch (error) {
    if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '项目内容重置失败')
  } finally {
    resetPending.value = false
  }
}

async function executeSnapshotRestore(snapshot: ProjectContentResetSnapshotSummary) {
  const request = resetRequest
  try {
    const { value } = await ElMessageBox.prompt(`输入项目号 ${snapshot.projectCode} 以恢复此快照。恢复仅能在项目尚未产生新内容时执行。`, '恢复项目内容快照', {
      type: 'warning', confirmButtonText: '确认恢复', cancelButtonText: '取消', inputPattern: new RegExp(`^${snapshot.projectCode.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}$`, 'i'), inputErrorMessage: '项目号不匹配',
    })
    if (request !== resetRequest || !props.modelValue || !props.canResetContent) return
    resetPending.value = true
    await restoreProjectContent(props.project.id, snapshot.id, value, props.token ?? '')
    await props.onContentResetComplete?.()
    await refreshResetReadiness()
    ElMessage.success('项目内容快照已恢复')
  } catch (error) {
    if (error !== 'cancel' && error !== 'close') ElMessage.error(error instanceof Error ? error.message : '快照恢复失败')
  } finally {
    resetPending.value = false
  }
}
</script>

<template>
  <el-drawer :model-value="modelValue" :title="`项目设置 · ${project.code}`" size="720px" :close-on-click-modal="!pending && !resetPending" @update:model-value="emit('update:modelValue', $event)">
    <section class="pdm-project-settings" aria-label="项目设置内容">
      <nav class="pdm-project-settings__tabs" role="tablist" aria-label="项目设置选项卡">
        <button type="button" role="tab" :aria-selected="activeSettingsTab === 'dingtalk'" @click="selectSettingsTab('dingtalk')">钉钉群绑定</button>
        <button v-if="canControlWork" type="button" role="tab" :aria-selected="activeSettingsTab === 'work-control'" @click="selectSettingsTab('work-control')">执行状态</button>
        <button v-if="canCopyContent" type="button" role="tab" :aria-selected="activeSettingsTab === 'copy'" @click="selectSettingsTab('copy')">项目复制</button>
        <button v-if="canResetContent" type="button" role="tab" :aria-selected="activeSettingsTab === 'reset'" @click="selectSettingsTab('reset')">项目重置</button>
      </nav>
      <section v-if="canCopyContent" v-show="activeSettingsTab === 'copy'" class="pdm-project-settings__section" aria-labelledby="pdm-project-copy-settings-title">
        <header>
          <h3 id="pdm-project-copy-settings-title">项目复制</h3>
          <p>BOM 优先复制定版。未定版时须确认最新正式版，计划外采购不随项目复制。</p>
        </header>
        <div class="pdm-project-staffing-form" aria-label="复制项目内容设置">
          <label class="pdm-dialog-field">目标项目<el-input :model-value="`${project.code} · ${project.name}`" disabled /></label>
          <label class="pdm-dialog-field">源项目<el-select v-model="copyInput.sourceProjectId" filterable placeholder="选择已有项目" style="width:100%" @change="refreshCopyPreview(true)"><el-option v-for="item in copySourceProjects" :key="item.id" :label="`${item.code} · ${item.name}`" :value="item.id" /></el-select></label>
          <div class="pdm-dialog-field">
            <span>默认复制内容</span>
            <el-checkbox v-model="copyInput.copyModels" @change="refreshCopyPreview()">3D 图档</el-checkbox>
            <el-checkbox v-model="copyInput.copyDrawings" @change="refreshCopyPreview()">2D 图档</el-checkbox>
            <el-checkbox v-model="copyInput.copyBom" @change="refreshCopyPreview()">BOM</el-checkbox>
            <el-checkbox v-model="copyInput.copyValidationItems" @change="refreshCopyPreview()">验证计划检查项目</el-checkbox>
          </div>
          <div v-if="copyPreview" class="pdm-dialog-field">
            <span>其他项目文件夹（仅“气路时序”默认勾选）</span>
            <el-checkbox-group v-model="copyInput.folderIds" @change="refreshCopyPreview()">
              <div v-for="folder in copyPreview.folders" :key="folder.id"><el-checkbox :value="folder.id">{{ folder.path }}（{{ folder.fileCount }} 个文件）</el-checkbox></div>
            </el-checkbox-group>
          </div>
          <p v-if="copyPreviewPending" class="pdm-counter-note">正在检查源文件、目标空白状态和权限…</p>
          <template v-else-if="copyPreview">
            <p class="pdm-counter-note">预检范围：3D {{ copyPreview.modelCount }}，2D {{ copyPreview.drawingCount }}，BOM {{ copyPreview.bomItemCount }}，验证检查项 {{ copyPreview.validationItemCount }}，项目文件 {{ copyPreview.projectFileCount }}；共 {{ formatCopyBytes(copyPreview.totalBytes) }}。</p>
            <p v-for="basis in copyPreview.designSources" :key="basis" class="pdm-counter-note">{{ basis }}</p>
            <p v-for="reason in copyPreview.blockingReasons" :key="reason" class="pdm-counter-note is-warning">不能复制：{{ reason }}</p>
            <p v-for="warning in copyPreview.warnings" :key="warning" class="pdm-counter-note">提示：{{ warning }}</p>
            <section v-if="plannedOutsideRows.length" class="pdm-copy-review" aria-labelledby="pdm-copy-review-title">
              <div class="pdm-copy-review__heading">
                <h4 id="pdm-copy-review-title">计划外发布与拟复制数量</h4>
                <button type="button" class="pdm-secondary-action" :disabled="pending || copyConfirmPending" @click="refreshCopyPreview()">重新预检</button>
              </div>
              <p v-if="copyReviewRows.length" class="pdm-counter-note" :class="{ 'is-warning': pendingCopyReviews > 0 }" role="status">
                {{ pendingCopyReviews ? `${pendingCopyReviews} 项待核对，请逐项填写拟复制数量。填 0 表示跳过该物料。` : '已填写全部待核对物料的拟复制数量。' }}
              </p>
              <article v-for="row in plannedOutsideRows" :key="row.sourceBomItemId" class="pdm-copy-review__row">
                <div class="pdm-copy-review__heading">
                  <strong>{{ [row.materialCode, row.materialName].filter(Boolean).join(' · ') || '物料名称待补充' }}</strong>
                  <span v-if="row.requiresReview" class="pdm-counter-note is-warning">待核对</span>
                </div>
                <small v-if="row.bomKind || row.specification || row.sourceConfiguration" class="pdm-copy-review__context">
                  {{ [copyRowLocation(row), row.specification, row.sourceConfiguration].filter(Boolean).join(' · ') }}
                </small>
                <div class="pdm-copy-review__quantities">
                  <span>源 BOM 数量 <strong>{{ copyQuantityText(row.currentQuantity, row.unitCode) }}</strong></span>
                  <span>设计用量 <strong>{{ copyQuantityText(row.designQuantity, row.unitCode) }}</strong></span>
                  <label v-if="row.requiresReview">
                    拟复制数量
                    <input v-model.number="copyReviewQuantities[row.sourceBomItemId]" v-quantity="requiresWholeQuantity(row.unitCode)"
                      type="number" min="0" step="any" placeholder="请填写" :disabled="pending || copyConfirmPending"
                      :aria-label="[row.materialCode, row.materialName, copyRowLocation(row), '拟复制数量'].filter(Boolean).join(' ')"
                      :aria-invalid="copyReviewQuantities[row.sourceBomItemId] !== undefined && copyReviewQuantities[row.sourceBomItemId] !== '' && !validCopyQuantity(row)">
                    {{ u9UnitName(row.unitCode) }}
                  </label>
                  <span v-else>拟复制数量 <strong>{{ row.designQuantity === 0 ? '跳过' : copyQuantityText(row.designQuantity, row.unitCode) }}</strong></span>
                </div>
                <p v-if="copyReviewQuantities[row.sourceBomItemId] !== undefined && copyReviewQuantities[row.sourceBomItemId] !== '' && !validCopyQuantity(row)" class="pdm-counter-note is-warning">
                  {{ requiresWholeQuantity(row.unitCode) ? '请填写非负整数，整数部分最多 14 位。' : '请填写非负数量，整数部分最多 14 位，小数部分最多 4 位。' }}
                </p>
                <details v-if="row.releases.length" class="pdm-copy-review__history">
                  <summary v-if="row.releases.length === 1">{{ row.releases[0]?.reason }} · {{ copyQuantityText(row.releases[0]?.publishedQuantity ?? null, row.releases[0]?.unitCode ?? '') }}</summary>
                  <summary v-else>查看 {{ row.releases.length }} 次计划外发布</summary>
                  <ul>
                    <li v-for="release in row.releases" :key="release.releasePackageId">
                      {{ release.packageNumber }} · {{ formatSettingsDate(release.publishedAt) }} · {{ release.reason }} · 本次发布 {{ copyQuantityText(release.publishedQuantity, release.unitCode) }}
                    </li>
                  </ul>
                </details>
              </article>
            </section>
          </template>
          <PanelActions v-else-if="copyInput.sourceProjectId"><button type="button" class="pdm-secondary-action" :disabled="pending" @click="refreshCopyPreview()">重新预检</button></PanelActions>
          <p v-else class="pdm-counter-note">目标项目必须先创建。选择源项目后，系统会检查目标是否已有同类内容。</p>
        </div>
      </section>
      <section v-if="canResetContent && activeSettingsTab === 'reset'" class="pdm-project-settings__section pdm-project-settings__danger" aria-labelledby="pdm-project-reset-settings-title">
        <header><h3 id="pdm-project-reset-settings-title">项目重置</h3><p>重置和恢复须对范围内每个项目拥有查看内容、写入和重置权限。项目基本信息和人员分配保留，业务内容可在30天内整项恢复。</p></header>
        <el-alert title="危险操作" type="error" :closable="false" description="存在签出或进行中的任务时，普通重置会被拒绝。强制重置会中断项目内任务。已发布内容、正在向外部发布和待处理的外部同步仍会阻止重置。项目计划和验证计划会一并进入快照。" />
        <div class="pdm-reset-scope">
          <el-checkbox v-model="includeChildren" :disabled="resetPending" @change="refreshResetReadiness">同时重置下属子项目</el-checkbox>
          <PanelActions><button type="button" class="pdm-secondary-action" :disabled="resetPending" @click="refreshResetReadiness">{{ resetPending ? '正在检查…' : '重新检查范围' }}</button></PanelActions>
        </div>
        <template v-if="resetReadiness">
          <p class="pdm-counter-note">重置范围：{{ resetReadiness.includedProjects.map(item => item.code).join('、') }}</p>
          <div class="pdm-reset-counts"><span v-for="(count, label) in resetReadiness.counts" :key="label"><strong>{{ count }}</strong>{{ label }}</span></div>
          <el-alert v-if="resetReadiness.blockers.length" :title="resetReadiness.canForceReset ? '普通重置受阻，可选择强制重置' : '当前不能重置'" type="error" :closable="false"><ul><li v-for="blocker in resetReadiness.blockers" :key="blocker">{{ blocker }}</li></ul></el-alert>
          <div v-if="resetReadiness.restorableSnapshots.length" class="pdm-reset-snapshots"><strong>30天内可恢复的快照</strong><div v-for="snapshot in resetReadiness.restorableSnapshots" :key="snapshot.id"><span>{{ formatSettingsDate(snapshot.createdAt) }} · <PersonName :name="displayUserName(snapshot.createdBy)" /> · {{ snapshot.reason }}</span><button type="button" class="pdm-secondary-action" :disabled="resetPending" @click="executeSnapshotRestore(snapshot)">恢复</button></div></div>
          <el-checkbox v-if="resetReadiness.canForceReset" v-model="forceReset" :disabled="resetPending">强制释放编辑权限并中断项目内任务</el-checkbox>
          <p v-if="resetReadiness.canForceReset" class="pdm-counter-note is-warning">未存档的客户端修改不会进入快照；已发布内容、正在向外部发布和待处理的外部同步仍不能强制重置。</p>
          <template v-if="(resetReadiness.canReset || resetReadiness.canForceReset) && Object.values(resetReadiness.counts).some(count => count > 0)">
            <label class="pdm-dialog-field">重置原因 <b>*</b><el-input v-model="resetReason" type="textarea" :rows="3" maxlength="500" show-word-limit placeholder="请填写可审计的重置原因" /></label>
            <label class="pdm-dialog-field">输入项目号确认 <b>*</b><el-input v-model="resetConfirmation" :placeholder="`请输入 ${project.code}`" /></label>
            <PanelActions><button type="button" class="pdm-danger-action" :disabled="resetPending || (!resetReadiness.canReset && !forceReset) || !resetReason.trim() || resetConfirmation.trim().toLocaleLowerCase() !== project.code.toLocaleLowerCase()" @click="executeProjectReset">{{ resetPending ? '正在重置…' : forceReset ? '强制重置项目内容' : '重置项目内容' }}</button></PanelActions>
          </template>
          <p v-else-if="resetReadiness.canReset" class="pdm-counter-note">当前项目没有可重置的业务内容。</p>
        </template>
      </section>
      <ProjectDingTalkBinding v-if="modelValue && activeSettingsTab === 'dingtalk'" :key="project.id" :project-id="project.id" :token="token ?? ''" />
      <ProjectWorkControlPanel v-if="modelValue && canControlWork && activeSettingsTab === 'work-control'" :key="project.id" :project-id="project.id" :token="token ?? ''" />
    </section>
    <template #footer>
      <button type="button" class="pdm-secondary-action" :disabled="pending" @click="closeSettings">取消</button>
      <button v-if="canCopyContent && activeSettingsTab === 'copy'" type="button" class="pdm-primary-action" :disabled="!canConfirmCopy" @click="executeProjectCopy">{{ pending ? '正在复制…' : '确认复制' }}</button>
    </template>
  </el-drawer>
</template>

<style scoped>
.pdm-copy-review { min-width: 0; display: grid; gap: 8px; }
.pdm-copy-review__heading, .pdm-copy-review__quantities { display: flex; align-items: center; flex-wrap: wrap; gap: 8px 16px; }
.pdm-copy-review__heading { justify-content: space-between; }
.pdm-copy-review__heading h4, .pdm-copy-review .pdm-counter-note { margin: 0; }
.pdm-copy-review .pdm-counter-note.is-warning { color: var(--pdm-orange); background: var(--pdm-orange-soft); }
.pdm-copy-review__heading strong { min-width: 0; overflow-wrap: anywhere; }
.pdm-copy-review__row { display: grid; gap: 6px; padding: 8px 0; border-top: 1px solid var(--pdm-border-soft); }
.pdm-copy-review__quantities label { display: flex; align-items: center; flex-wrap: wrap; gap: 6px; }
.pdm-copy-review__quantities input {
  width: 104px;
  max-width: 100%;
  padding-inline: 8px;
  border: 1px solid var(--pdm-container-border, var(--pdm-border));
  background: var(--pdm-surface);
  color: var(--pdm-text);
}
.pdm-copy-review__quantities input:not(:disabled):hover { border-color: var(--pdm-theme-accent-border); }
.pdm-copy-review__quantities input:focus-visible { outline: 1px solid var(--pdm-theme-accent); }
.pdm-copy-review__quantities input[aria-invalid="true"] { border-color: var(--pdm-orange); }
.pdm-copy-review__history, .pdm-copy-review__context { color: var(--pdm-muted); overflow-wrap: anywhere; }
.pdm-copy-review__history summary { cursor: pointer; }
.pdm-copy-review__history ul { margin: 4px 0 0; padding-inline-start: 20px; }
.pdm-project-settings{display:flex;flex-direction:column;gap:18px}.pdm-project-settings__tabs{display:flex;gap:4px;padding:3px;border:1px solid var(--pdm-border);border-radius:7px;background:var(--pdm-surface-muted)}.pdm-project-settings__tabs button{flex:1;min-height:var(--pdm-tab-secondary);border:0;border-radius:5px;background:transparent;color:var(--pdm-muted);font-weight:600;cursor:pointer}.pdm-project-settings__tabs button[aria-selected="true"]{background:var(--pdm-surface); color:var(--pdm-text);box-shadow:0 1px 4px var(--pdm-shadow)}.pdm-project-settings__section{display:flex;flex-direction:column;gap:14px;padding-bottom:18px;border-bottom:1px solid var(--pdm-border)}.pdm-project-settings__section header h3{margin:0 0 5px}.pdm-project-settings__section header p{margin:0;color:var(--pdm-muted)}.pdm-project-settings__danger{border:1px solid var(--pdm-danger-border);border-radius:8px;padding:16px;background:var(--pdm-danger-soft)}.pdm-reset-scope{display:flex;align-items:center;justify-content:space-between;gap:12px}.pdm-reset-counts{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:8px}.pdm-reset-counts span{display:flex;align-items:baseline;gap:7px;padding:9px 11px;border:1px solid var(--pdm-border-soft);border-radius:6px;background:var(--pdm-surface);color:var(--pdm-muted)}.pdm-reset-counts strong{font-size:18px;color:var(--pdm-text)}.pdm-reset-snapshots{display:flex;flex-direction:column;gap:8px}.pdm-reset-snapshots>div{display:flex;align-items:center;justify-content:space-between;gap:12px;padding:8px 10px;border:1px solid var(--pdm-border-soft);border-radius:6px;background:var(--pdm-surface)}.pdm-reset-snapshots span{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.pdm-project-settings__danger ul{margin:8px 0 0;padding-left:20px}.pdm-dialog-field b{color:var(--pdm-danger)}.pdm-danger-action{align-self:flex-start;min-height:var(--pdm-button-default);border:1px solid var(--pdm-danger);border-radius:5px;padding:0 14px;background:var(--pdm-danger);color:var(--pdm-surface);cursor:pointer}.pdm-danger-action:disabled{cursor:not-allowed;opacity:.45}
</style>
