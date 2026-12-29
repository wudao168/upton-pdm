<script setup lang="ts">
import { newProjectProduct, productError } from '../projectProducts'
import ProjectProducts from './ProjectProducts.vue'
import ProductCategoriesDialog from './ProductCategoriesDialog.vue'
import CompanyName from './CompanyName.vue'
import CustomerSelect from './CustomerSelect.vue'
import PersonName from './PersonName.vue'
import SearchField from './SearchField.vue'
import UserSelect from './UserSelect'
import { computed, nextTick, reactive, ref, watch } from 'vue'
import { File, Plus, RefreshCw, Trash2, Upload, X } from '@lucide/vue'
import { ElMessage } from '../statusMessage'
import ProjectApplicationSnapshot from './ProjectApplicationSnapshot.vue'
import ProjectApplicationBudget from './ProjectApplicationBudget.vue'
import ApplicationBudgetChanges from './ApplicationBudgetChanges.vue'
import ProjectApplicationSettlement from './ProjectApplicationSettlement.vue'
import ProjectApplicationContractFields from './ProjectApplicationContractFields.vue'
import ProjectPresalesChecklist from './ProjectPresalesChecklist.vue'
import { createClientUuid } from '../clientId'
import { applicationApprovalReserve, completeApplicationBudget, copyApplicationBudget } from '../applicationBudget'
import { applicationSettlementError, copyApplicationSettlement, newApplicationSettlementLine } from '../applicationSettlement'
import { PdmApiError, readProjectApplications, readProjectApplication, saveProjectApplication, actProjectApplication, approveProjectApplication, supplementProjectApplicationContract, uploadProjectApplicationPresalesFile, cancelProjectApplicationPresalesUpload, saveProjectApplicationPresales, supplementProjectApplicationPresales, downloadProjectApplicationPresalesFile } from '../api'
import { contractDraftError, copyContractDraft, copyPresalesItems, maxProjectApplicationPresalesFiles, pendingApplicationContract, type ProjectApplication, type ProjectApplicationInput, type ProjectApplicationDetail, type ProjectApplicationView, type ProjectApplicationApprovalInput, type ProjectApplicationContractDraft, type ProjectApplicationPresalesFile, type ProjectApplicationPresalesItem } from '../projectApplications'

const props = defineProps<{ token: string; currentUsername: string; active: boolean; requestedId?: string; canOpenProject?: (id: string, tab: 'budget' | 'files') => boolean; openProject?: (id: string, tab: 'budget' | 'files') => Promise<boolean> }>()
const emit = defineEmits<{ open: [projectId: string]; changed: [] }>()
const view = ref<ProjectApplicationView | null>(null)
const detail = ref<ProjectApplicationDetail | null>(null)
const loading = ref(false), pending = ref(false), error = ref('')
const query = ref(''), status = ref(''), kind = ref('')
const categoriesOpen = ref(false)
const formOpen = ref(false), detailOpen = ref(false), approvalOpen = ref(false)
const formTab = ref('info')
const detailTab = ref('detail-info')
const approvalHeading = ref<HTMLHeadingElement | null>(null)
const editing = ref<ProjectApplication | null>(null)
const presalesPicker = ref<HTMLInputElement | null>(null)
const presalesFiles = ref<ProjectApplicationPresalesFile[]>([])
const presalesItems = ref(copyPresalesItems())
const detailPresalesItems = ref(copyPresalesItems())
const presalesReviewed = ref(false)
const presalesMode = ref<'application' | 'collaborate' | 'supplement'>('application')
const supplementItem = ref<ProjectApplicationPresalesItem | null>(null)
const newSupplementName = ref<string | null>(null)
const formSurface = ref<HTMLElement | null>(null)
const formTitle = computed(() => presalesMode.value === 'supplement' ? '补充售前资料'
  : presalesMode.value === 'collaborate' ? '确认售前资料' : editing.value ? '修改立项申请' : '新建立项申请')
const detailPresalesFiles = computed(() => [...(detail.value?.application.presalesFiles ?? []), ...(detail.value?.application.presalesSupplementFiles ?? [])])
const presalesChanged = ref(false)
const presalesBusy = ref(false)
const presalesUploadName = ref('')
const presalesProgress = ref(0)
const presalesCancelling = ref(false)
let presalesUploadController: AbortController | null = null
const unboundPresalesFiles = new Set<string>()
const formBusy = computed(() => pending.value || presalesBusy.value)
const canPickPresalesFiles = computed(() => !formBusy.value && presalesFiles.value.length < maxProjectApplicationPresalesFiles)
const removablePresalesFileIds = computed(() => presalesFiles.value.filter(file =>
  presalesMode.value !== 'collaborate' || unboundPresalesFiles.has(file.id)).map(file => file.id))
const formBudgetAccess = computed(() => editing.value?.data ?? view.value)
const canViewFormBudget = computed(() => formBudgetAccess.value?.canViewBudget === true)
const canEditFormBudget = computed(() => canViewFormBudget.value && formBudgetAccess.value?.canEditBudget === true)
const approvalBudgetAccess = computed(() => detail.value?.application.data)
const canViewApprovalBudget = computed(() => approvalBudgetAccess.value?.canViewBudget === true)
const canEditApprovalBudget = computed(() => canViewApprovalBudget.value && approvalBudgetAccess.value?.canEditBudget === true)
const customerChoice = ref('')
const blank = (): ProjectApplicationInput & { contract: ProjectApplicationContractDraft } => ({ customerId: null, customerName: '', projectName: '', orderDate: null, deliveryDate: null, salesUsername: '', presalesUsernames: [], remarks: '', isSpecial: false, budgetAmounts: copyApplicationBudget(), products: [], settlementLines: [], contract: copyContractDraft() })
const form = reactive(blank())
const approvalData = reactive(blank())
const approvalReserve = computed(() => canEditApprovalBudget.value
  ? applicationApprovalReserve(detail.value?.application.data.input.budgetAmounts, approvalData.budgetAmounts ?? {})
  : null)
const approvalOverrun = computed(() => {
  const reserve = approvalReserve.value ?? 0
  return reserve < 0
    ? `执行预算已超出原立项预算 ${(-reserve).toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })} 元，请调整费用后再批准。`
    : ''
})
const contractSupplement = ref(copyContractDraft())
const approval = reactive<ProjectApplicationApprovalInput>({ expectedRowVersion: 0, customerId: '', projectTypeCode: '', equipmentTypeCode: 0, quantity: 1, bomItemCategoryCode: '0301', projectAlias: '', comment: '' })
const returnReason = ref('')
const approvedData = computed(() => detail.value?.history.find(entry => entry.approvedData)?.approvedData)
const hasSupplement = computed(() => detail.value?.history.some(entry => entry.supplementedContract))
const currentAccount = computed(() => props.currentUsername.trim().toLowerCase())
const formPresalesPeople = computed(() => {
  if (presalesMode.value === 'collaborate') return detail.value?.presalesPeople ?? []
  const allowed = new Set([props.currentUsername, ...form.presalesUsernames].map(account => account.toLowerCase()))
  return (view.value?.people ?? []).filter(person => allowed.has(person.username.toLowerCase()))
})
function isApplicant(application: ProjectApplication) {
  return !!currentAccount.value && application.applicant.trim().toLowerCase() === currentAccount.value
}
function canReview(application: ProjectApplication, permitted = application.canApprove) {
  return view.value?.canApprove === true && permitted === true && application.status === '待审批'
    && !!currentAccount.value && !!application.applicant.trim() && !isApplicant(application)
}
const canReviewDetail = computed(() => !!detail.value && canReview(detail.value.application, detail.value.canApprove))
const canSupplementContract = computed(() => !!detail.value?.canSupplementContract && view.value?.canApply
  && detail.value.application.status === pendingApplicationContract && isApplicant(detail.value.application))
const filtered = computed(() => (view.value?.applications ?? []).filter(x => {
  const needle = query.value.trim().toLowerCase()
  return (!status.value || x.status === status.value) && (!kind.value || x.data.input.isSpecial === (kind.value === '特殊'))
    && (!needle || [x.number, x.data.input.customerName, x.data.input.projectName, x.applicantName, x.data.salesName, x.projectCode].some(v => v?.toLowerCase().includes(needle)))
}))
let loadGeneration = 0
let detailGeneration = 0
async function load() {
  const generation = ++loadGeneration
  loading.value = true; error.value = ''
  try { const value = await readProjectApplications(props.token); if (generation === loadGeneration) view.value = value }
  catch (cause) { if (generation === loadGeneration) error.value = failure(cause, '立项申请读取失败，请刷新重试。') }
  finally { if (generation === loadGeneration) loading.value = false }
}
function failure(cause: unknown, fallback: string) { return cause instanceof PdmApiError ? cause.message : fallback }
async function show(id: string) {
  const generation = ++detailGeneration
  try {
    const value = await readProjectApplication(id, props.token)
    if (generation !== detailGeneration) return
    detail.value = value
    detailPresalesItems.value = copyPresalesItems(value.application.presalesItems)
    detailTab.value = value.application.presalesOnly ? 'detail-presales' : 'detail-info'
    contractSupplement.value = copyContractDraft(value.application.contract)
    returnReason.value = ''; approvalOpen.value = false; detailOpen.value = true
  }
  catch (cause) { if (generation === detailGeneration) ElMessage.error(failure(cause, '申请详情读取失败，请刷新重试。')) }
}
function copyApplicationDraft({ data }: ProjectApplication) {
  const input = data.input
  return { ...input, products: (input.products ?? []).map(row => ({ ...row, tags: [...row.tags] })), presalesUsernames: [...(input.presalesUsernames ?? [])],
    budgetAmounts: copyApplicationBudget(data.canViewBudget ? input.budgetAmounts : null),
    settlementLines: copyApplicationSettlement(input.settlementLines), contract: copyContractDraft(input.contract) }
}
const supplementTarget = computed(() => detailTab.value === 'detail-budget' ? 'budget' : 'files')
const canResubmit = computed(() => detail.value?.canEdit && detail.value.application.status === '待审批')
const canOpenSupplement = computed(() => {
  const id = detail.value?.application.projectId
  return !!id && props.canOpenProject?.(id, supplementTarget.value)
})
async function supplement() {
  const app = detail.value?.application
  if (!app || pending.value) return
  const tab = supplementTarget.value
  if (canResubmit.value) {
    detailOpen.value = false
    edit(app)
    formTab.value = tab === 'budget' ? 'budget' : 'presales'
  } else if (app.projectId && canOpenSupplement.value && await props.openProject?.(app.projectId, tab)) {
    detailOpen.value = false
  }
}
function edit(value?: ProjectApplication) {
  presalesMode.value = 'application'
  supplementItem.value = null
  newSupplementName.value = null
  formTab.value = 'info'
  editing.value = value ?? null
  presalesFiles.value = [...(value?.presalesFiles ?? [])]
  presalesItems.value = copyPresalesItems(value?.presalesItems)
  presalesReviewed.value = false
  presalesChanged.value = false
  Object.assign(form, value ? copyApplicationDraft(value) : blank())
  if (!form.products?.length) form.products = [newProjectProduct()]
  if (!value) form.settlementLines = [newApplicationSettlementLine()]
  customerChoice.value = value?.data.input.customerId || value?.data.input.customerName || ''
  formOpen.value = true
}
function openPresalesEditor(item?: ProjectApplicationPresalesItem, newItem = false) {
  const value = detail.value?.application
  if (!value) return
  editing.value = value
  presalesMode.value = item ? 'supplement' : 'collaborate'
  supplementItem.value = item ?? null
  newSupplementName.value = newItem ? '' : null
  presalesItems.value = copyPresalesItems(value.presalesItems)
  presalesFiles.value = item ? [] : [...(value.presalesFiles ?? [])]
  presalesChanged.value = false
  formTab.value = 'presales'
  formOpen.value = true
}
function addPresalesSupplement() {
  openPresalesEditor({ key: createClientUuid(), name: '', status: 'unconfirmed', fileIds: [] }, true)
}
async function uploadPresalesFiles(event: Event) {
  const input = event.target as HTMLInputElement
  const files = Array.from(input.files ?? [])
  input.value = ''
  if (!files.length || formBusy.value) return
  if (files.length + presalesFiles.value.length > maxProjectApplicationPresalesFiles)
    return ElMessage.warning(`售前资料最多上传 ${maxProjectApplicationPresalesFiles} 个文件，请减少本次选择。`)
  const controller = new AbortController()
  const token = props.token
  const applicationId = editing.value?.id
  presalesUploadController = controller
  presalesBusy.value = true
  try {
    for (const [index, file] of files.entries()) {
      presalesUploadName.value = `${index + 1}/${files.length} · ${file.name}`
      presalesProgress.value = 0
      try {
        const uploaded = await uploadProjectApplicationPresalesFile(file, token, percent => { presalesProgress.value = percent }, controller.signal, applicationId)
        presalesFiles.value.push(uploaded)
        unboundPresalesFiles.add(uploaded.id)
        presalesChanged.value = true
      } catch (cause) {
        if (controller.signal.aborted) break
        ElMessage.error(`${file.name} · ${failure(cause, '售前资料上传失败，请重试。')}`)
      }
      if (controller.signal.aborted) break
    }
  } finally {
    presalesUploadController = null
    presalesBusy.value = false
    presalesCancelling.value = false
    presalesUploadName.value = ''
  }
}
function cancelPresalesTransfer() {
  if (presalesProgress.value >= 95) return
  presalesCancelling.value = true
  presalesUploadController?.abort()
}
function warnOnFormTab(tab: 'info' | 'budget' | 'presales', message: string) {
  formTab.value = tab
  ElMessage.warning(message)
}
async function removePresalesFile(file: ProjectApplicationPresalesFile) {
  if (formBusy.value || !removablePresalesFileIds.value.includes(file.id)) return
  presalesBusy.value = true
  try {
    if (unboundPresalesFiles.has(file.id)) {
      await cancelProjectApplicationPresalesUpload(file.id, props.token, editing.value?.id)
      unboundPresalesFiles.delete(file.id)
    }
    presalesFiles.value = presalesFiles.value.filter(item => item.id !== file.id)
    presalesItems.value = presalesItems.value.map(item => item.fileIds.includes(file.id) ? {
      ...item, fileIds: item.fileIds.filter(id => id !== file.id),
      status: item.status === 'provided' && item.fileIds.length === 1 ? 'unconfirmed' : item.status,
    } : item)
    presalesChanged.value = true
  } catch (cause) { ElMessage.error(failure(cause, '售前资料移除失败，请重试。')) }
  finally { presalesBusy.value = false }
}
watch(formOpen, async (open) => {
  if (open) return
  const items = [...unboundPresalesFiles]
  const token = props.token
  const applicationId = editing.value?.id
  unboundPresalesFiles.clear()
  for (const id of items) await cancelProjectApplicationPresalesUpload(id, token, applicationId).catch(() => undefined)
})
watch([presalesItems, () => form.presalesUsernames, () => presalesFiles.value.length], () => { presalesReviewed.value = false }, { flush: 'sync' })
function checkPresales(submit: boolean) {
  for (const item of presalesItems.value) {
    const title = item.name.trim()
    const error = !title ? '请填写新增资料项的名称。'
      : item.status === 'provided' && item.fileIds.length === 0 ? `请为「${title}」关联已上传文件。`
      : item.status === 'pending' && (!item.note?.trim() || !item.responsible || !item.dueDate) ? `请填齐「${title}」的待补原因、补件人和预计日期。`
      : item.status === 'notApplicable' && !item.note?.trim() ? `请填写「${title}」不适用的原因。`
      : submit && item.status === 'unconfirmed' ? `请确认「${title}」是否提供。` : ''
    if (!error) continue
    warnOnFormTab('presales', error)
    void nextTick(() => formSurface.value?.querySelector<HTMLElement>(`[data-presales-key="${item.key}"]`)?.focus())
    return false
  }
  if (submit && !presalesReviewed.value) {
    warnOnFormTab('presales', '请勾选「已核对售前资料」，再提交立项申请。')
    return false
  }
  return true
}
async function savePresalesOnly() {
  const application = editing.value
  if (!application || formBusy.value) return
  const item = supplementItem.value
  if (newSupplementName.value !== null && !newSupplementName.value.trim()) return ElMessage.warning('请填写补充资料名称。')
  if (item && presalesFiles.value.length === 0) return ElMessage.warning('请上传补充文件。')
  if (!item && !checkPresales(false)) return
  pending.value = true
  try {
    const value = item
      ? await supplementProjectApplicationPresales(application.id, item.key, {
        expectedRowVersion: application.rowVersion, fileIds: presalesFiles.value.map(file => file.id), newItemName: newSupplementName.value ?? undefined,
      }, props.token)
      : await saveProjectApplicationPresales(application.id, {
        expectedRowVersion: application.rowVersion, items: presalesItems.value, addedFileIds: [...unboundPresalesFiles],
      }, props.token)
    unboundPresalesFiles.clear()
    detail.value = value
    detailPresalesItems.value = copyPresalesItems(value.application.presalesItems)
    formOpen.value = false
    detailTab.value = 'detail-presales'
    ElMessage.success(item ? '资料已归档到主项目的售前资料目录。' : '售前资料确认已保存。')
    await load()
  } catch (cause) { ElMessage.error(failure(cause, '售前资料保存失败，请刷新核对。')) }
  finally { pending.value = false }
}
async function downloadPresales(file: ProjectApplicationPresalesFile) {
  const applicationId = detail.value?.application.id
  if (!applicationId) return
  try { await downloadProjectApplicationPresalesFile(applicationId, file, props.token) }
  catch (cause) { ElMessage.error(failure(cause, '售前资料下载失败，请重试。')) }
}
async function save(submit: boolean) {
  if (formBusy.value) return
  submit ||= editing.value?.status === '待审批'
  const customer = view.value?.customers.find(x => x.id === customerChoice.value)
  const data: ProjectApplicationInput = { ...form, projectName: form.projectName.trim(), customerId: customer?.id ?? null, customerName: customer?.name ?? customerChoice.value.trim(),
    orderDate: form.orderDate || null, deliveryDate: form.deliveryDate || null, presalesUsernames: [...form.presalesUsernames], settlementLines: copyApplicationSettlement(form.settlementLines?.filter(line => line.content.trim() || line.quantity != null || line.unitPrice != null || line.note?.trim())) }
  if (submit && (!data.customerName || !data.projectName || !data.deliveryDate || !data.salesUsername))
    return warnOnFormTab('info', '请填写客户、项目名称、交货日期和销售经理。')
  const contractError = contractDraftError(form.contract, submit && !data.isSpecial)
  if (contractError) return warnOnFormTab('info', contractError)
  const settlementError = applicationSettlementError(data.settlementLines, submit)
  if (settlementError) return warnOnFormTab('budget', settlementError)
  if (!canEditFormBudget.value) delete data.budgetAmounts
  if (submit && canEditFormBudget.value && formBudgetAccess.value?.requiresBudget === true && !completeApplicationBudget(form.budgetAmounts))
    return warnOnFormTab('budget', '请补齐物料成本和人工成本预算；无费用的项目请填写0，也可先保存草稿。')
  const invalidProduct = productError(data.products, submit)
  if (invalidProduct) return warnOnFormTab('presales', invalidProduct)
  if (!checkPresales(submit)) return
  pending.value = true
  try {
    const presalesFileIds = presalesChanged.value ? presalesFiles.value.map(file => file.id) : undefined
    const saved = await saveProjectApplication(editing.value?.id, { data, expectedRowVersion: editing.value?.rowVersion ?? 0, submit,
      presalesFileIds, presalesItems: presalesItems.value, presalesReviewed: submit && presalesReviewed.value }, props.token)
    unboundPresalesFiles.clear()
    formOpen.value = false
    ElMessage.success(submit ? '立项申请已提交，等待计划管理审批。' : '立项申请草稿已保存。')
    await load(); await show(saved.id); emit('changed')
  } catch (cause) { ElMessage.error(failure(cause, '申请保存失败，请稍后重试。')) }
  finally { pending.value = false }
}
async function prepareApproval() {
  if (!canReviewDetail.value || !detail.value || !view.value) return
  const app = detail.value.application, options = view.value.numberingOptions
  Object.assign(approval, { expectedRowVersion: app.rowVersion, customerId: app.data.input.customerId || '', projectTypeCode: options.projectTypes.find(x => x.isActive)?.code ?? '',
    equipmentTypeCode: options.equipmentTypes.find(x => x.isActive)?.code ?? 0, quantity: 1, bomItemCategoryCode: '0301', projectAlias: '', comment: '' })
  Object.assign(approvalData, copyApplicationDraft(app))
  detailTab.value = 'detail-info'
  approvalOpen.value = true
  await nextTick()
  approvalHeading.value?.scrollIntoView?.({ block: 'start' })
  approvalHeading.value?.focus({ preventScroll: true })
}
function warnOnDetailTab(tab: 'detail-info' | 'detail-budget', message: string) {
  detailTab.value = tab
  ElMessage.warning(message)
}
async function act(action: 'withdraw' | 'return' | 'approve') {
  if (!detail.value || pending.value) return
  if (action === 'withdraw' ? !detail.value.canWithdraw : !canReviewDetail.value) return
  if (action === 'return' && !returnReason.value.trim()) return warnOnDetailTab('detail-info', '请填写退回原因。')
  if (action === 'approve' && !approval.customerId) return warnOnDetailTab('detail-info', '请关联从U9C同步的正式客户档案。')
  const projectName = approvalData.projectName.trim()
  if (action === 'approve' && !projectName) return warnOnDetailTab('detail-info', '请填写项目名称。')
  const contractError = action === 'approve' ? contractDraftError(approvalData.contract, !approvalData.isSpecial) : ''
  if (contractError) return warnOnDetailTab('detail-info', contractError)
  const settlementError = action === 'approve' ? applicationSettlementError(approvalData.settlementLines, true) : null
  if (settlementError) return warnOnDetailTab('detail-budget', settlementError)
  if (action === 'approve' && approvalOverrun.value) return warnOnDetailTab('detail-budget', approvalOverrun.value)
  const budgetAmounts = approvalReserve.value == null ? approvalData.budgetAmounts : { ...approvalData.budgetAmounts, RiskReserve: approvalReserve.value }
  if (action === 'approve' && canEditApprovalBudget.value && approvalBudgetAccess.value?.requiresBudget === true && !completeApplicationBudget(budgetAmounts))
    return warnOnDetailTab('detail-budget', '请补齐物料成本和人工成本预算；无费用的项目请填写0。')
  pending.value = true
  try {
    const app = detail.value.application
    if (action === 'approve') {
      const projectData: ProjectApplicationInput = { ...approvalData, budgetAmounts, projectName, customerId: approval.customerId,
        orderDate: approvalData.orderDate || null, deliveryDate: approvalData.deliveryDate || null, presalesUsernames: [...approvalData.presalesUsernames], settlementLines: copyApplicationSettlement(approvalData.settlementLines) }
      if (!canEditApprovalBudget.value) delete projectData.budgetAmounts
      const saved = await approveProjectApplication(app.id, { ...approval, projectData }, props.token)
      ElMessage.success(saved.status === pendingApplicationContract ? '主项目已创建，请申请人补齐合同资料。' : '申请已批准，主项目已自动创建。')
    } else {
      await actProjectApplication(app.id, action, { expectedRowVersion: app.rowVersion, comment: returnReason.value }, props.token)
      ElMessage.success(action === 'return' ? '申请已退回，原提交内容已保留。' : '申请已撤回，原提交记录已保留。')
    }
    await load(); await show(app.id); emit('changed')
  } catch (cause) { ElMessage.error(failure(cause, '操作失败，请刷新申请状态后重试。')) }
  finally { pending.value = false }
}
async function saveContractSupplement() {
  if (!detail.value || !canSupplementContract.value || pending.value) return
  const contractError = contractDraftError(contractSupplement.value, true)
  if (contractError) return ElMessage.warning(contractError)
  const app = detail.value.application
  pending.value = true
  try {
    await supplementProjectApplicationContract(app.id, { expectedRowVersion: app.rowVersion, contract: contractSupplement.value }, props.token)
    ElMessage.success('合同资料已补齐，立项申请已完成。')
    await load(); await show(app.id); emit('changed')
  } catch (cause) { ElMessage.error(failure(cause, '合同资料保存失败，请刷新申请后重试。')) }
  finally { pending.value = false }
}
function formatTime(value: string) { return new Date(value).toLocaleString('zh-CN', { hour12: false }) }
watch(() => props.token, () => {
  loadGeneration++
  detailGeneration++
  view.value = null
  detail.value = null
  editing.value = null
  formOpen.value = false
  detailOpen.value = false
  approvalOpen.value = false
  Object.assign(form, blank())
  Object.assign(approvalData, blank())
}, { flush: 'sync' })
watch(() => [props.active, props.token] as const, ([active, token]) => { if (active && token) void load() }, { immediate: true })
watch(() => [props.active, props.requestedId, props.token] as const, ([active, id, token]) => { if (active && id && token) void show(id) }, { immediate: true })
</script>

<template>
  <section class="pdm-panel project-applications" aria-label="立项申请" :aria-busy="loading">
    <ProductCategoriesDialog v-if="view?.canManageProductCategories && view.productCatalog" v-model="categoriesOpen"
      :catalog="view.productCatalog" :token="token" @saved="view.productCatalog = $event; emit('changed')" />
    <div class="application-toolbar">
      <button v-if="view?.canManageProductCategories" type="button" class="pdm-secondary-action" @click="categoriesOpen = true">产品分类</button>
      <button v-if="view?.canApply" class="pdm-primary-action" :disabled="pending" @click="edit()"><Plus :size="15" />新建申请</button>
      <label class="application-search"><SearchField><input v-model="query" aria-label="搜索立项申请" placeholder="申请单号、客户、项目或人员"></SearchField></label>
      <select v-model="status" aria-label="筛选申请状态"><option value="">全部状态</option><option v-for="item in ['草稿','待审批','已退回','已撤回',pendingApplicationContract,'已批准']" :key="item">{{ item }}</option></select>
      <select v-model="kind" aria-label="筛选立项方式"><option value="">全部立项方式</option><option value="正常">正常立项</option><option value="特殊">特殊立项</option></select>
      <button class="pdm-secondary-action" :disabled="loading" @click="load"><RefreshCw :size="14" />刷新</button>
      <span class="application-count">共 {{ filtered.length }} 条</span>
    </div>
    <p v-if="error" role="alert" class="application-error">{{ error }}</p>
    <div class="application-table-wrap">
      <table class="application-table" data-pdm-min-width="980">
        <colgroup><col style="width: 190px !important" /><col span="10" /></colgroup>
        <thead><tr><th>申请单号</th><th>立项方式</th><th>客户名称</th><th>项目名称</th><th>申请人</th><th>销售经理</th><th>订单日期</th><th>交货日期</th><th>状态</th><th>关联项目</th><th>操作</th></tr></thead>
        <tbody><tr v-for="app in filtered" :key="app.id"><td class="application-number"><button type="button" class="pdm-project-code-link" :title="app.number" @click="show(app.id)">{{ app.number }}</button></td><td><span :class="{ 'application-special': app.data.input.isSpecial }">{{ app.data.input.isSpecial ? '特殊立项' : '正常立项' }}</span></td><td><CompanyName :name="app.data.input.customerName || '—'" /></td><td>{{ app.data.input.projectName || '未命名草稿' }}</td><td><PersonName :name="app.applicantName" /></td><td><PersonName :name="app.data.salesName || '—'" /></td><td>{{ app.data.input.orderDate || '未填写' }}</td><td>{{ app.data.input.deliveryDate || '—' }}</td><td><span class="pdm-status" :class="app.status === '已批准' ? 'is-ok' : 'is-warn'">{{ app.status }}</span></td><td><button v-if="app.projectId" class="pdm-text-action" @click="emit('open', app.projectId)">{{ app.projectCode }}</button><span v-else>—</span></td><td><button class="pdm-text-action" @click="show(app.id)">{{ canReview(app) ? '引用并审批' : '查看详情' }}</button></td></tr>
          <tr v-if="!loading && !filtered.length"><td colspan="11" class="application-empty">{{ query || status || kind ? '没有符合条件的申请，请调整筛选。' : '暂无立项申请。' }}</td></tr></tbody>
      </table>
    </div>

    <el-dialog v-model="formOpen" :title="formTitle" width="min(760px, 94vw)" :close-on-click-modal="!formBusy" :close-on-press-escape="!formBusy" :show-close="!formBusy" append-to-body>
      <form ref="formSurface" aria-label="立项申请表单" @submit.prevent="presalesMode === 'application' ? save(true) : savePresalesOnly()">
        <p v-if="presalesMode === 'application' && editing?.status === '待审批'" class="application-hint">保存修改后将生成新的提交版本，原申请及历史记录保留，审批人需重新引用最新版本。</p>
        <el-tabs v-model="formTab" class="application-tabs" aria-label="立项申请分组">
          <el-tab-pane v-if="presalesMode === 'application'" label="立项信息" name="info">
            <div class="application-form application-create-form application-tab-scroll">
              <el-radio-group v-model="form.isSpecial" class="application-wide application-modes" aria-label="立项方式">
                <el-radio :value="false" class="application-mode">
                  <strong>正常立项</strong><small>合同已签，按合同立项</small>
                </el-radio>
                <el-radio :value="true" class="application-mode">
                  <strong>特殊立项</strong><small>合同未签，提前启动</small>
                </el-radio>
              </el-radio-group>
              <div class="application-wide application-identity">
                <label>客户名称 <em>*</em><CustomerSelect v-model="customerChoice" aria-label="客户名称" allow-create default-first-option placeholder="搜索或输入客户全称" style="width:100%" :customers="view?.customers" /></label>
                <label>项目名称 <em>*</em><input v-model="form.projectName" aria-label="项目名称" :disabled="pending" maxlength="200" /></label>
              </div>
              <ProjectApplicationContractFields v-model="form.contract" class="application-wide" :required="!form.isSpecial" :disabled="pending" />
              <label>订单日期（选填）<input v-model="form.orderDate" aria-label="订单日期" type="date"></label>
              <label>交货日期 <em>*</em><input v-model="form.deliveryDate" aria-label="交货日期" type="date"></label>
              <label>销售经理 <em>*</em><UserSelect v-model="form.salesUsername" aria-label="销售经理" filterable placeholder="请选择销售经理"><el-option v-for="person in view?.people" :key="person.username" :value="person.username" :label="person.displayName" /></UserSelect></label>
              <label>售前工程师（选填）<UserSelect v-model="form.presalesUsernames" aria-label="售前工程师" multiple filterable placeholder="可选择多位工程师"><el-option v-for="person in view?.people" :key="person.username" :value="person.username" :label="person.displayName" /></UserSelect></label>
              <label class="application-wide">备注<textarea v-model="form.remarks" aria-label="备注" maxlength="2000" rows="2" placeholder="特殊立项可在此说明提前启动原因"></textarea></label>
            </div>
          </el-tab-pane>
          <el-tab-pane v-if="presalesMode === 'application'" label="结算预算" name="budget">
            <div class="application-tab-scroll application-tab-budget">
              <ProjectApplicationSettlement v-model="form.settlementLines" :disabled="pending" />
              <ProjectApplicationBudget v-if="canViewFormBudget" v-model="form.budgetAmounts" :readonly="!canEditFormBudget" />
              <p v-else class="application-hint">当前账号无立项预算查看权限。可直接提交申请，已填预算将保留。</p>
            </div>
          </el-tab-pane>
          <el-tab-pane label="售前资料" name="presales">
            <section class="application-tab-scroll application-tab-files" aria-label="售前资料">
              <ProjectProducts v-if="presalesMode === 'application'" v-model="form.products" editable :disabled="formBusy"
                :catalog="view?.productCatalog" :manage="view?.canManageProductCategories" @manage="categoriesOpen = true">
                <template #before-actions>
                  <el-checkbox v-model="presalesReviewed" class="presales-review" :disabled="formBusy">已核对售前资料</el-checkbox>
                </template>
              </ProjectProducts>
              <header v-if="presalesMode === 'supplement'" class="pdm-folder-toolbar">
                <p v-if="newSupplementName !== null">保存后归入主项目的售前资料目录。</p>
                <p v-else-if="supplementItem">{{ supplementItem.name }} · 保存后归入主项目的售前资料目录。</p>
                <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="!canPickPresalesFiles" @click="presalesPicker?.click()"><Upload :size="15" />上传文件</button>
              </header>
              <input ref="presalesPicker" type="file" multiple hidden aria-label="上传售前资料" @change="uploadPresalesFiles">
              <label v-if="presalesMode === 'supplement' && newSupplementName !== null" class="pdm-folder-toolbar">
                <el-input v-model="newSupplementName" :maxlength="100" :disabled="formBusy" aria-label="补充资料名称" placeholder="补充资料名称" />
              </label>
              <div v-if="presalesUploadName" class="application-upload-strip" role="status">
                <span :title="presalesUploadName">{{ presalesCancelling ? '正在取消上传' : `正在上传 ${presalesUploadName}` }}</span>
                <el-progress :percentage="presalesProgress" aria-label="售前资料上传进度" />
                <button type="button" class="pdm-text-action" aria-label="取消上传" title="取消上传" :disabled="presalesCancelling || presalesProgress >= 95" @click="cancelPresalesTransfer"><X :size="15" /></button>
              </div>
              <ProjectPresalesChecklist v-if="presalesMode !== 'supplement'" v-model="presalesItems" :files="presalesFiles"
                :people="formPresalesPeople" :disabled="formBusy" :removable-file-ids="removablePresalesFileIds" editable
                @remove-file="removePresalesFile">
                <template #upload>
                  <button type="button" class="pdm-primary-action" data-pdm-primary :disabled="!canPickPresalesFiles" @click="presalesPicker?.click()"><Upload :size="15" />上传文件</button>
                </template>
              </ProjectPresalesChecklist>
              <div v-else-if="presalesFiles.length" class="pdm-file-table-wrap">
                <table class="pdm-file-detail-table" aria-label="售前资料文件">
                  <colgroup><col><col class="application-file-size"><col class="application-file-actions"></colgroup>
                  <thead><tr><th>文件名</th><th>大小</th><th>操作</th></tr></thead>
                  <tbody>
                    <tr v-for="file in presalesFiles" :key="file.id">
                      <td><span class="pdm-file-name" :title="file.fileName"><File :size="15" /><span>{{ file.fileName }}</span></span></td>
                      <td>{{ file.length.toLocaleString('zh-CN') }} B</td>
                      <td><button type="button" class="pdm-danger-action" title="移除" :disabled="formBusy" :aria-label="`移除 ${file.fileName}`" @click="removePresalesFile(file)"><Trash2 :size="14" /></button></td>
                    </tr>
                  </tbody>
                </table>
              </div>
              <p v-else class="application-hint">暂无已上传文件</p>
            </section>
          </el-tab-pane>
        </el-tabs>
      </form>
      <template #footer>
        <button class="pdm-secondary-action" :disabled="formBusy" @click="formOpen = false">取消</button>
        <template v-if="presalesMode === 'application'">
          <button v-if="editing?.status !== '待审批'" class="pdm-secondary-action" :disabled="formBusy" @click="save(false)">保存草稿</button>
          <button class="pdm-primary-action" :disabled="formBusy" @click="save(true)">{{ pending ? '正在保存…' : editing?.status === '待审批' ? '保存修改并重新提交' : '提交申请' }}</button>
        </template>
        <button v-else class="pdm-primary-action" :disabled="formBusy || (presalesMode === 'supplement' && !presalesFiles.length)" @click="savePresalesOnly">
          {{ pending ? '正在保存…' : presalesMode === 'supplement' ? '保存并归档' : '保存确认' }}
        </button>
      </template>
    </el-dialog>

    <el-dialog v-model="detailOpen" title="立项申请详情" width="min(920px, 94vw)" :close-on-click-modal="!pending" :close-on-press-escape="!pending" :show-close="!pending" append-to-body>
      <template v-if="detail">
        <div class="application-detail-title"><strong>{{ detail.application.number }}</strong><span class="pdm-status is-warn">{{ detail.application.status }}</span><span v-if="detail.application.data.input.isSpecial" class="application-special">特殊立项</span><span>第 {{ detail.application.revision }} 次提交</span></div>
        <el-tabs v-model="detailTab" class="application-tabs application-detail-tabs" aria-label="立项申请详情分组">
          <el-tab-pane v-if="!detail.application.presalesOnly" label="立项信息" name="detail-info">
            <div class="application-tab-scroll">
              <h3>原申请资料</h3>
              <dl class="application-data"><dt>客户名称</dt><dd><CompanyName :name="detail.application.data.input.customerName || '—'" /></dd><dt>项目名称</dt><dd>{{ detail.application.data.input.projectName || '—' }}</dd><dt>申请人</dt><dd><PersonName :name="detail.application.applicantName" /></dd><dt>立项方式</dt><dd>{{ detail.application.data.input.isSpecial ? '特殊立项（合同未签，提前启动）' : '正常立项' }}</dd><dt>订单日期</dt><dd>{{ detail.application.data.input.orderDate || '未填写' }}</dd><dt>交货日期</dt><dd>{{ detail.application.data.input.deliveryDate || '未填写' }}</dd><dt>销售经理</dt><dd><PersonName :name="detail.application.data.salesName || '—'" /></dd><dt>售前工程师</dt><dd><PersonName :name="detail.application.data.presalesPeople.map(x => x.displayName).join('、') || '—'" /></dd><dt>备注</dt><dd class="application-wide">{{ detail.application.data.input.remarks || '—' }}</dd></dl>
              <ProjectApplicationContractFields :model-value="detail.application.data.input.contract" readonly />
              <p v-if="detail.application.projectId">已生成主项目：<button class="pdm-text-action" @click="emit('open', detail.application.projectId); detailOpen = false">{{ detail.application.projectCode }}</button></p>
              <section v-if="approvedData" aria-label="最终建项资料"><h3>最终建项资料</h3><ProjectApplicationSnapshot :data="approvedData" information-only /></section>
              <section v-if="detail.application.status === pendingApplicationContract" aria-label="待补合同资料">
                <h3>待补合同资料</h3>
                <p class="application-special-note">主项目已创建。请申请人补齐合同编号和合同明细，完成立项申请。</p>
                <form v-if="canSupplementContract" class="application-form" @submit.prevent="saveContractSupplement">
                  <ProjectApplicationContractFields v-model="contractSupplement" class="application-wide" required :disabled="pending" />
                  <div class="application-wide"><button type="submit" class="pdm-primary-action" :disabled="pending">保存合同资料</button></div>
                </form>
              </section>
              <section v-if="hasSupplement" aria-label="已补合同资料">
                <h3>已补合同资料</h3>
                <ProjectApplicationContractFields :model-value="detail.application.contract" readonly />
              </section>
              <p v-if="view?.canApprove && detail.application.status === '待审批' && isApplicant(detail.application)" class="application-hint">本人提交的申请不能自行批准或退回，请由其他有审批权限的人员处理。</p>
              <template v-if="canReviewDetail">
                <template v-if="approvalOpen">
                  <h3 ref="approvalHeading" tabindex="-1">审批建项资料（可修改）</h3>
                  <p class="application-hint">已引用第 {{ detail.application.revision }} 次申请。项目名称、日期、人员等资料均可调整，批准后按以下内容建项，原申请及修改记录保留。</p>
                  <div class="application-form application-approval-form">
                    <label class="application-wide">正式客户档案 <em>*</em><CustomerSelect v-model="approval.customerId" aria-label="正式客户档案" placeholder="请选择正式客户" :customers="view?.customers" /></label>
                    <label class="application-wide">立项方式<el-radio-group v-model="approvalData.isSpecial" aria-label="审批立项方式"><el-radio :value="false">正常立项</el-radio><el-radio :value="true">特殊立项（合同未签，提前启动）</el-radio></el-radio-group></label>
                    <label class="application-wide">项目名称 <em>*</em><input v-model="approvalData.projectName" aria-label="审批项目名称" :disabled="pending" maxlength="200" /></label>
                    <ProjectApplicationContractFields v-model="approvalData.contract" class="application-wide" :required="!approvalData.isSpecial" :disabled="pending" />
                    <label>订单日期（选填）<input v-model="approvalData.orderDate" aria-label="审批订单日期" type="date"></label>
                    <label>交货日期 <em>*</em><input v-model="approvalData.deliveryDate" aria-label="审批交货日期" type="date"></label>
                    <label>销售经理 <em>*</em><UserSelect v-model="approvalData.salesUsername" aria-label="审批销售经理" filterable placeholder="请选择销售经理"><el-option v-for="person in view?.people" :key="person.username" :value="person.username" :label="person.displayName" /></UserSelect></label>
                    <label>售前工程师（选填）<UserSelect v-model="approvalData.presalesUsernames" aria-label="审批售前工程师" multiple filterable placeholder="可选择多位工程师"><el-option v-for="person in view?.people" :key="person.username" :value="person.username" :label="person.displayName" /></UserSelect></label>
                    <label class="application-wide">备注<textarea v-model="approvalData.remarks" aria-label="审批备注" maxlength="2000" rows="2"></textarea></label>
                    <label class="application-half">项目类型<select v-model="approval.projectTypeCode" aria-label="项目类型"><option v-for="item in view?.numberingOptions.projectTypes.filter(x => x.isActive)" :key="item.code" :value="item.code">{{ item.code }} · {{ item.name }}</option></select></label>
                    <label class="application-half">设备类型<select v-model.number="approval.equipmentTypeCode" aria-label="设备类型"><option v-for="item in view?.numberingOptions.equipmentTypes.filter(x => x.isActive)" :key="item.code" :value="item.code">{{ item.code }} · {{ item.name }}</option></select></label>
                    <label class="application-half">BOM根节点类型<select v-model="approval.bomItemCategoryCode" aria-label="BOM根节点类型"><option value="0301">0301 · 产线</option><option value="0302">0302 · 设备</option></select></label>
                    <label class="application-half">数量<input v-model.number="approval.quantity" aria-label="数量" type="number" min="1" max="10000"></label>
                    <label class="application-wide">项目别名<input v-model="approval.projectAlias" aria-label="项目别名" maxlength="200"></label>
                    <label class="application-wide">审批意见<textarea v-model="approval.comment" aria-label="审批意见" rows="2" maxlength="2000"></textarea></label>
                  </div>
                </template>
                <div class="application-return"><label>退回原因（退回时必填）<textarea v-model="returnReason" aria-label="退回原因" rows="2" maxlength="2000"></textarea></label><button class="pdm-secondary-action" :disabled="pending" @click="act('return')">退回修改</button></div>
              </template>
              <h3>提交及审批记录 <small>按发生顺序保留，可展开查看每次内容</small></h3>
              <div class="application-history"><details v-for="entry in detail.history" :key="entry.id"><summary>{{ entry.action }} · <PersonName :name="entry.actorName" /> · {{ formatTime(entry.at) }} <span>第 {{ entry.revision }} 次提交</span></summary><dl class="application-data"><dt>客户名称</dt><dd><CompanyName :name="entry.data.input.customerName || '—'" /></dd><dt>项目名称</dt><dd>{{ entry.data.input.projectName || '—' }}</dd><dt>立项方式</dt><dd>{{ entry.data.input.isSpecial ? '特殊立项' : '正常立项' }}</dd><dt>订单日期</dt><dd>{{ entry.data.input.orderDate || '未填写' }}</dd><dt>交货日期</dt><dd>{{ entry.data.input.deliveryDate || '—' }}</dd><dt>销售经理</dt><dd><PersonName :name="entry.data.salesName || '—'" /></dd><dt>售前工程师</dt><dd><PersonName :name="entry.data.presalesPeople.map(x => x.displayName).join('、') || '—'" /></dd><dt>备注</dt><dd>{{ entry.data.input.remarks || '—' }}</dd></dl><ProjectApplicationContractFields :model-value="entry.data.input.contract" readonly /><ProjectApplicationSettlement :model-value="entry.data.input.settlementLines" readonly /><ProjectApplicationBudget v-if="entry.data.canViewBudget === true" :model-value="entry.data.input.budgetAmounts" readonly /><ProjectApplicationContractFields v-if="entry.supplementedContract" :model-value="entry.supplementedContract" readonly /><p v-if="entry.comment">意见：{{ entry.comment }}</p><p v-if="entry.approval">建项资料：客户 <CompanyName v-if="entry.approvedCustomerName" :name="entry.approvedCustomerName" /><template v-else>{{ entry.approval.customerId }}</template>；项目类型 {{ entry.approval.projectTypeCode }}；设备类型 {{ entry.approval.equipmentTypeCode }}；BOM {{ entry.approval.bomItemCategoryCode }}；数量 {{ entry.approval.quantity }}；别名 {{ entry.approval.projectAlias || '—' }}</p><section v-if="entry.approvedData" aria-label="历史最终建项资料"><h3>最终建项资料</h3><ProjectApplicationSnapshot :data="entry.approvedData" /></section><details v-if="entry.presalesItems?.length"><summary>售前资料确认记录</summary><ProjectPresalesChecklist :model-value="entry.presalesItems" :files="detailPresalesFiles" @download="downloadPresales" /></details><p v-if="entry.projectCode">生成主项目：{{ entry.projectCode }}</p></details></div>
            </div>
          </el-tab-pane>
          <el-tab-pane v-if="!detail.application.presalesOnly" label="结算预算" name="detail-budget">
            <div class="application-tab-scroll application-tab-budget">
              <p v-if="canOpenSupplement" class="application-hint">原申请和建项快照保留不变。最新执行预算请进入项目预算查看。</p>
              <section aria-label="原申请结算预算">
                <h3 v-if="approvedData || approvalOpen">原申请资料</h3>
                <ProjectApplicationSettlement :model-value="detail.application.data.input.settlementLines" readonly />
                <ApplicationBudgetChanges v-if="detail.application.data.canViewBudget && detail.budgetChanges"
                  :key="detail.application.id" :application-id="detail.application.id" :token="token"
                  :original="detail.application.data.input.budgetAmounts" :changes="detail.budgetChanges"
                  @updated="detail.budgetChanges = $event; emit('changed')" />
                <ProjectApplicationBudget v-else-if="detail.application.data.canViewBudget === true" :model-value="detail.application.data.input.budgetAmounts" readonly />
              </section>
              <section v-if="approvedData" aria-label="最终建项结算预算">
                <h3>最终建项资料</h3>
                <ProjectApplicationSettlement :model-value="approvedData.input.settlementLines" readonly />
                <ProjectApplicationBudget v-if="approvedData.canViewBudget === true" :model-value="approvedData.input.budgetAmounts" title="执行预算" readonly />
              </section>
              <section v-if="canReviewDetail && approvalOpen" aria-label="审批结算预算">
                <h3>审批结算预算</h3>
                <ProjectApplicationSettlement v-model="approvalData.settlementLines" :disabled="pending" />
                <ProjectApplicationBudget v-if="canViewApprovalBudget" v-model="approvalData.budgetAmounts" title="执行预算" :readonly="!canEditApprovalBudget" :auto-reserve="approvalReserve" />
                <p v-if="approvalOverrun" class="pdm-inline-warning" role="status">{{ approvalOverrun }}</p>
              </section>
            </div>
          </el-tab-pane>
          <el-tab-pane label="售前资料" name="detail-presales">
            <section class="application-tab-scroll application-tab-files" aria-label="售前资料">
              <ProjectProducts v-if="!detail.application.presalesOnly" :model-value="detail.application.data.input.products" />
              <div class="pdm-folder-toolbar">
                <p v-if="detail.application.presalesOnly">{{ detail.application.data.input.projectName || '未命名草稿' }}</p>
                <p v-else-if="detail.application.presalesReviewedAt" class="application-hint">
                  核对人 <PersonName :name="detail.application.presalesReviewerName || '姓名待补充'" /> · {{ formatTime(detail.application.presalesReviewedAt) }}
                </p>
                <p v-else class="application-hint">本申请尚无售前资料核对记录。</p>
                <button v-if="detail.canConfirmPresales" type="button" class="pdm-primary-action" :disabled="pending" @click="openPresalesEditor()">确认清单</button>
                <button v-if="detail.canSupplementPresales" type="button" class="pdm-primary-action" :disabled="pending || detailPresalesItems.length >= 40" @click="addPresalesSupplement">添加补充项</button>
              </div>
              <ProjectPresalesChecklist v-if="detail.application.presalesItems || detail.canSupplementPresales || detailPresalesFiles.length"
                :model-value="detail.application.presalesItems || detail.canSupplementPresales ? detailPresalesItems : []"
                :files="detailPresalesFiles" :supplementable="detail.canSupplementPresales" :disabled="pending" show-inbox
                @supplement="openPresalesEditor" @download="downloadPresales" />
              <p v-else class="application-hint">暂无已上传文件</p>
            </section>
          </el-tab-pane>
        </el-tabs>
      </template>
      <template #footer>
        <button v-if="canReviewDetail && !approvalOpen" type="button" class="pdm-primary-action" data-pdm-primary :disabled="pending" @click="prepareApproval">引用申请</button>
        <button type="button" class="pdm-danger-action" :disabled="pending" @click="detailOpen = false">关闭</button>
        <button v-if="detail?.canWithdraw" class="pdm-secondary-action" :disabled="pending" @click="act('withdraw')">撤回申请</button>
        <button v-if="detailTab !== 'detail-info' && !approvalOpen && (canResubmit || canOpenSupplement)" type="button" data-pdm-primary class="pdm-primary-action" :disabled="pending" @click="supplement">
          {{ canResubmit ? (supplementTarget === 'budget' ? '补录结算预算' : '补录售前资料') : (supplementTarget === 'budget' ? '进入项目预算' : '进入售前资料') }}
        </button>
        <button v-if="detail?.canEdit" class="pdm-primary-action" :disabled="pending" @click="detailOpen = false; edit(detail.application)">修改申请</button>
        <button v-if="canReviewDetail && approvalOpen" class="pdm-primary-action" :disabled="pending" @click="act('approve')">{{ pending ? '正在处理…' : '批准创建' }}</button>
      </template>
    </el-dialog>
  </section>
</template>

<style scoped>
.application-form.application-approval-form {
  grid-template-columns: repeat(4, minmax(0, 1fr));
}
.application-approval-form > .application-half {
  grid-column: span 2;
}
@media (max-width: 700px) {
  .application-form.application-approval-form {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
}
.application-modes.el-radio-group {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 200px), 1fr));
  gap: 14px;
  padding-block: 4px 12px;
}
.application-modes .application-mode {
  box-sizing: border-box;
  min-width: 0;
  height: 100%;
  min-height: 82px;
  margin: 0;
  padding: 16px;
  background: var(--pdm-surface);
  border-radius: var(--pdm-stat-card-radius);
  box-shadow: var(--pdm-stat-card-shadow);
  white-space: normal;
}
.application-mode :deep(.el-radio__label) { display: grid; gap: 8px; color: var(--pdm-text); }
.application-mode strong { font-size: var(--pdm-font-size-heading); }
.application-form .application-mode small { font-size: var(--pdm-font-size-caption); color: var(--pdm-muted); }
.application-modes .application-mode:is(.is-checked, :hover) { background: var(--pdm-selection-bg); }
.application-mode:has(:focus-visible) { outline: 2px solid var(--pdm-theme-accent); outline-offset: -2px; }
.application-identity { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 14px; min-width: 0; }
.application-identity > label { display: flex; flex-direction: column; align-items: stretch; min-width: 0; gap: 4px; font-size: var(--pdm-font-size-body); }
.application-identity input { min-width: 0; box-sizing: border-box; }
.application-identity input[aria-label="项目名称"] { height: 28px; padding: 5px 8px; border: 1px solid var(--pdm-container-border, var(--pdm-border)); border-radius: 8px; background: var(--pdm-surface); color: var(--pdm-text); font: inherit; }
.application-tabs { min-width: 0; }
.application-tab-scroll { max-height: calc(100dvh - 160px); overflow: auto; min-width: 0; }
.application-detail-tabs .application-tab-scroll { max-height: calc(100dvh - 200px); padding-inline: 2px; }
.application-detail-tabs .application-tab-scroll > h3:first-child { margin-top: 0; }
.application-detail-tabs .application-tab-budget > section { display: grid; gap: 8px; }
.application-tab-budget { display: grid; gap: 8px; padding: 1px 2px 8px; }
.presales-review { height: 28px; margin: 0; }
.application-tab-files .pdm-folder-toolbar { align-items: center; flex-wrap: wrap; padding: 8px 12px; }
.application-tab-files .pdm-folder-toolbar p { flex: 1 1 210px; }
.application-tab-files .pdm-file-name > span { overflow: hidden; text-overflow: ellipsis; }
.application-file-size { width: 24%; }
.application-file-actions { width: 72px; }
.application-upload-strip { display: flex; align-items: center; gap: 8px; padding: 8px 14px; background: var(--pdm-theme-accent-soft); border-bottom: 1px solid var(--pdm-theme-accent-soft-strong); }
.application-upload-strip > span { max-width: 48%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.application-upload-strip :deep(.el-progress) { flex: 1; min-width: 0; }
.application-table:not(.pdm-fit-columns) th.application-number { width: 190px !important; }
.application-number > button { display: inline-block; max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.application-form.application-create-form{grid-template-columns:repeat(4,minmax(0,1fr));gap:8px 14px;margin:0;overflow-x:hidden;padding:1px 2px 8px}.application-create-form>label{gap:4px;font-size:12px}.application-create-form>label>input,.application-create-form>label>textarea{padding:5px 8px}.application-create-form>label>textarea{min-height:44px;max-height:70px;resize:vertical}.application-create-form small{font-size:11px}
.project-applications{display:flex;flex-direction:column;min-width:0;min-height:0;flex:1;padding:12px;gap:10px;overflow:hidden}.application-toolbar{display:flex;align-items:center;gap:8px;flex-wrap:wrap}.application-search{display:flex;align-items:center;flex:0 1 250px;min-width:0;max-width:100%}.application-search input{border:0!important;min-width:0}.application-count{margin-left:auto;color:var(--pdm-muted);font-size:12px}.application-hint{margin:0;font-size:12px;color:var(--pdm-muted)}.application-error{color:var(--el-color-danger)}.application-table-wrap{flex:1;min-width:0;min-height:0;overflow:auto}.application-table{width:100%;min-width:980px;table-layout:fixed;border-collapse:collapse;font-size:12px}.application-table th,.application-table td{padding:9px 8px;border-bottom:1px solid var(--pdm-border-soft);text-align:center;vertical-align:middle;white-space:nowrap;max-width:220px;overflow:hidden;text-overflow:ellipsis}.application-table th{position:sticky;top:0;background:var(--pdm-table-header);z-index:1}.application-table tbody tr:nth-child(even){background:var(--pdm-row-stripe)}.application-empty{text-align:center!important;height:120px;color:var(--pdm-muted)}.application-special{display:inline-block;color:var(--el-color-warning-dark-2);background:var(--el-color-warning-light-9);border:1px solid var(--el-color-warning-light-5);padding:2px 5px;border-radius:3px;font-size:11px}.application-form{display:grid;grid-template-columns:1fr 1fr;gap:14px 18px;margin:12px 0}.application-form>label,.application-return label{display:flex;flex-direction:column;gap:6px;align-items:stretch;font-size:13px;min-width:0}.application-form em{display:contents;color:var(--el-color-danger);font-style:normal}.application-wide{grid-column:1/-1}.application-form small,h3 small{font-size:12px;color:var(--pdm-muted);font-weight:400}.application-form>label>input,.application-form>label>select,.application-form>label>textarea,.application-return textarea,.application-toolbar select,.application-toolbar input{padding:7px 9px;font:inherit;color:var(--pdm-text);background:var(--pdm-surface);border:1px solid var(--pdm-border);border-radius:4px;min-width:0}.application-special-note{margin:0;padding:10px;background:var(--el-color-warning-light-9);font-size:12px}.application-detail-title{display:flex;gap:12px;align-items:center;flex-wrap:wrap;font-size:12px}.application-data{display:grid;grid-template-columns:95px 1fr 95px 1fr;border-top:1px solid var(--pdm-border-soft);border-left:1px solid var(--pdm-border-soft);font-size:12px}.application-data dt,.application-data dd{margin:0;padding:9px;border-right:1px solid var(--pdm-border-soft);border-bottom:1px solid var(--pdm-border-soft);white-space:pre-wrap;overflow-wrap:anywhere}.application-data dt{background:var(--pdm-table-header);color:var(--pdm-muted)}.application-data .application-wide{grid-column:2/-1}.application-return{display:flex;gap:12px;align-items:flex-end;margin-top:16px;padding-top:12px;border-top:1px solid var(--pdm-border)}.application-return label{flex:1}.application-history details{border:1px solid var(--pdm-border);border-radius:4px;margin-bottom:8px;padding:10px;font-size:12px}.application-history summary{cursor:pointer}.application-history summary span{float:right;color:var(--pdm-muted)}.application-history p{white-space:pre-wrap;overflow-wrap:anywhere}h3{font-size:14px;margin:20px 0 10px}button{display:inline-flex;align-items:center;gap:4px} :deep(.el-select){width:100%}
@media(max-width:700px){.application-form.application-create-form{grid-template-columns:repeat(2,minmax(0,1fr))}.application-form{grid-template-columns:1fr}.application-data{grid-template-columns:90px 1fr}.application-toolbar{align-items:stretch}.application-search{flex:1 1 250px}.application-history summary span{float:none;display:block;margin-top:5px}}
.pdm-file-name[draggable="true"] { cursor: grab; }
</style>
