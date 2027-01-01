<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref, shallowRef } from 'vue'
import { PdmDatePicker } from '../datePickers'
import { useUserDisplayName } from '../userDisplay'
import { u9UnitName } from '../u9Units'
import { productionRequestId } from '../productionTracking'
import { supplyReworkTrace } from '../supplyReworkTrace'
import { readSupplyDetail, saveSupplyDetail, saveSupply, supplyCommands, supplyPlan,
  supplyDetailPermissions as permission, type SupplyBoard, type SupplyDetail, type SupplyNode, type SupplyRow } from '../productionSupply'
import { userErrorMessage } from '../userErrorMessage'
import ProductionLotAction from './ProductionLotAction.vue'
import ProductionSupplyEntry from './ProductionSupplyEntry.vue'
import ProductionSupplyCommercial from './ProductionSupplyCommercial.vue'
import ProductionSupplyEvidence from './ProductionSupplyEvidence.vue'
import SupplyDetailTable from './SupplyDetailTable.vue'

const props = defineProps<{ token: string; username: string; items: SupplyRow[]; board: SupplyBoard; initialTab: string;
  bulkContact: boolean; canFollow: boolean; canAssign: boolean; backLabel?: string; preloaded?: SupplyDetail; focusVisit?: string }>()
const emit = defineEmits<{ back: []; changed: []; visits: [] }>()
const tabs = ['物料', '工序节点', '分批交付', '交期留痕', '催办记录', '异常', '变更', '质检', '返工记录', '价格', '附件']
const activeTab = ref(props.bulkContact ? '催办记录' : props.initialTab)
const loaded = shallowRef<SupplyDetail>()
const row = computed(() => loaded.value?.batch ?? props.items[0]!)
const today = computed(() => loaded.value?.today ?? props.board.today)
const visibleTabs = computed(() => tabs.filter(tab => tab !== '价格' ? tab !== '附件' || can(permission.evidence) : can(permission.price)))
const can = (code: string) => loaded.value?.permissions.includes(code) ?? false
const canEdit = computed(() => !loading.value && !!loaded.value && props.canFollow && row.value.canEdit)
const canDeliver = computed(() => !loading.value && !!loaded.value && props.canAssign)
const loading = ref(false), saving = ref(false), loadError = ref(''), message = ref(''), success = ref('')
const focusBack = ref<HTMLButtonElement>()
const detailController = shallowRef<AbortController>()
const draft = reactive({
  modulePosition: '', impactStage: '', category: '',
  due: '', dueReason: '', duePerson: '', dueConfirmed: '',
  channel: props.board.channels[0] || '电话', contact: '', contactConfirmed: '', contactText: '', next: '',
  issueType: '', party: '', measure: '', solution: '', recover: '', escalated: false,
  closing: '', closeNote: '', number: '', changeNote: '', proposedQuantity: '' as number | '', proposedPrice: '' as number | '', proposedPromise: '',
})
const nodes = ref<SupplyNode[]>([])
const operation = ref<'delivery' | 'receipt' | 'inspection' | 'receiptAgain' | 'recheck' | ''>(props.initialTab === '返工记录' ? 'delivery' : '')
const reworkCommand = ref<'ReworkPromise' | 'ReworkContact' | ''>('')
const showGenerate = computed(() => canEdit.value && row.value.pending && !row.value.log.nodes.some(n => !!n.actual))
const label = useUserDisplayName()
const time = (value?: string | null) => value ? new Date(value).toLocaleString('zh-CN', { hour12: false }) : '—'
const printable = (value?: string | number | null) => value === null || value === undefined || value === '' ? '—' : value
const impact = (before?: number | string, after?: number | string) =>
  after == null ? '—' : before === after ? '未变化' : printable(before) + ' → ' + after
const priceImpacts = computed(() => new Map(loaded.value?.commercial?.changes.map(c => [c.id, impact(c.previous, c.proposed)])))
const trace = computed(() => supplyReworkTrace(row.value))
const unit = computed(() => u9UnitName(row.value.unit))
const events = computed(() => row.value.events ?? [])
const deliveries = computed(() => [...events.value].reverse().filter(e => ['ExternalDelivered','QualityReceived','ReworkDelivered','ReworkReceived','Pass'].includes(e.kind)))
const inspections = computed(() => [...events.value].reverse().filter(e => ['QualityReceived','ReworkReceived','Pass','Rework','ReworkCompleted','Scrap','StageScrap'].includes(e.kind)))
const changes = computed(() => [...row.value.log.entries].reverse().filter(e => e.kind === 'Change' && e.change))
const promises = computed(() => [...row.value.log.entries].reverse().filter(e => e.kind === 'Promise' || e.kind === 'ReworkPromise'))
const contacts = computed(() => [...row.value.log.entries].reverse().filter(e => e.kind === 'Contact' || e.kind === 'ReworkContact'))
const issues = computed(() => {
  const entries = row.value.log.entries
  const closed = new Map(entries.filter(e => e.kind === 'Resolve').map(e => [e.issueId, e]))
  return entries.filter(e => e.kind === 'Issue').reverse().map(entry => ({ entry, closed: closed.get(entry.requestId) }))
})
const files = computed(() => loaded.value?.files.filter(file => !file.visitId) ?? [])
const received = computed(() => events.value.filter(e => e.kind === 'QualityReceived').reduce((sum, e) => sum + e.quantity, 0))
const inspectionKinds = ['Pass', 'Rework', 'Scrap', 'ConcessionAccepted', 'SupplierReturned']
const operationKinds = computed(() => {
  if (activeTab.value === '分批交付') return operation.value === 'delivery' ? ['ExternalDelivered'] : []
  if (activeTab.value === '返工记录') return operation.value === 'delivery' ? ['ReworkDelivered'] : []
  if (activeTab.value !== '质检') return []
  if (operation.value === 'receipt') return ['QualityReceived']
  if (operation.value === 'receiptAgain') return ['ReworkReceived']
  return operation.value === 'inspection' || operation.value === 'recheck' ? inspectionKinds : []
})

function selectTab(tab: string) {
  if (tab === activeTab.value) return
  activeTab.value = tab
  operation.value = ''
  reworkCommand.value = ''
  message.value = ''
  success.value = ''
}

function resetData() {
  const log = row.value.log
  draft.category = log.category || '机加工'
  draft.modulePosition = log.material?.modulePosition || ''
  draft.impactStage = log.material?.impactStage || ''
  nodes.value = log.nodes.map(node => ({ ...node }))
}

async function load(reset = true) {
  detailController.value?.abort()
  const request = new AbortController()
  detailController.value = request
  loadError.value = ''
  loading.value = true
  try {
    const data = await readSupplyDetail(props.token, row.value, request.signal)
    if (request.signal.aborted) return
    loaded.value = data
    if (reset) resetData()
    if (!visibleTabs.value.includes(activeTab.value)) activeTab.value = '物料'
  } catch (error) {
    if (!request.signal.aborted) {
      loaded.value = undefined
      loadError.value = userErrorMessage(error instanceof Error ? error.message : '跟单详情读取失败，请刷新。')
    }
  } finally {
    if (!request.signal.aborted) loading.value = false
  }
}

onMounted(async () => {
  await nextTick()
  focusBack.value?.focus()
  if (props.preloaded) {
    loaded.value = props.preloaded
    resetData()
  } else if (!props.bulkContact) await load()
})
onBeforeUnmount(() => detailController.value?.abort())

let retry: { key: string; id: string; commands?: ReturnType<typeof supplyCommands> } | undefined
async function perform(key: string, task: (id: string) => Promise<unknown>) {
  if (saving.value || loading.value) return false
  if (retry?.key !== key) retry = { key, id: productionRequestId() }
  saving.value = true
  message.value = ''
  success.value = ''
  try {
    await task(retry.id)
    retry = undefined
    emit('changed')
    success.value = '已保存。'
    if (props.bulkContact) emit('back')
    else await load()
    return true
  } catch (error) {
    message.value = userErrorMessage(error instanceof Error ? error.message : '保存未确认，请核对网络后重试。')
    return false
  } finally { saving.value = false }
}

const cmd = (kind: string, fields: Record<string, unknown>) => {
  const items = props.bulkContact ? props.items : [row.value]
  if (!props.bulkContact && !canEdit.value) return Promise.resolve(false)
  const values = { kind, ...fields }
  return perform(JSON.stringify([items.map(item => [item.lotId, item.version]), values]), () => {
    retry!.commands ??= supplyCommands(items, values)
    return saveSupply(props.token, row.value.releaseId, retry!.commands)
  })
}

function submitDetail(action: string, input: Record<string, unknown>) {
  if (!canEdit.value) return Promise.resolve(false)
  const payload = { action, ...input, version: row.value.version }
  return perform(JSON.stringify(payload), requestId => saveSupplyDetail(props.token, row.value, { ...payload, requestId }))
}

function generate() {
  if (!showGenerate.value) return
  const category = row.value.urgent ? '加急-' + draft.category : draft.category
  const template = props.board.templates[category] ?? props.board.templates[draft.category] ?? []
  if (!template.length) { message.value = '该采购类别还没有配置工序模板。'; return }
  const end = row.value.promise
  const start = loaded.value?.drawingIssuedOn || today.value
  nodes.value = supplyPlan(template, start, end)
  message.value = ''
}
function saveMaterial() {
  return cmd('Material', { category: draft.category, material: { modulePosition: draft.modulePosition, impactStage: draft.impactStage } })
}
function saveNodes() {
  return cmd('Plan', { category: draft.category, nodes: nodes.value.map(n => ({ ...n, actual: n.actual || null })) })
}
async function savePromise(again = false) {
  if (await cmd(again ? 'ReworkPromise' : 'Promise', { text: draft.dueReason, date: draft.due || null,
    counterparty: draft.duePerson, confirmedOn: draft.dueConfirmed || null })) {
    draft.due = draft.dueReason = draft.dueConfirmed = draft.duePerson = ''
    reworkCommand.value = ''
  }
}
async function saveContact(again = false) {
  if (await cmd(again ? 'ReworkContact' : 'Contact', { channel: draft.channel, text: draft.contactText,
    date: draft.next || null, counterparty: draft.contact, confirmedOn: draft.contactConfirmed || null })) {
    draft.contactText = draft.contact = draft.contactConfirmed = draft.next = ''
    reworkCommand.value = ''
  }
}
async function saveIssue() {
  if (await cmd('Issue', { issueType: draft.issueType, party: draft.party, text: draft.measure,
    solution: draft.solution, date: draft.recover || null, escalated: draft.escalated })) {
    draft.issueType = draft.party = draft.measure = draft.solution = draft.recover = ''
    draft.escalated = false
  }
}
async function closeIssue() {
  if (await cmd('Resolve', { text: draft.closeNote, issueId: draft.closing })) draft.closing = draft.closeNote = ''
}
async function registerChange() {
  const proposed = (n: number | '') => n === '' ? null : n
  if (await submitDetail('Change', { change: { changeNumber: draft.number, text: draft.changeNote,
    proposedQuantity: proposed(draft.proposedQuantity), date: draft.proposedPromise || null }, proposedPrice: proposed(draft.proposedPrice) })) {
    draft.number = draft.changeNote = draft.proposedQuantity = draft.proposedPrice = draft.proposedPromise = ''
  }
}
async function movementUpdated(refresh?: { reason?: string }) {
  emit('changed')
  message.value = refresh?.reason ?? ''
  success.value = refresh ? '' : '操作已保存。'
  await load(false)
}
</script>

<template>
  <section class="supply-detail" aria-label="外协跟单工作台" :aria-busy="loading || saving"
    @input.capture="success = ''" @submit.capture="success = ''" @click.capture="success = ''">
    <header class="supply-detail-header">
      <div>
        <button ref="focusBack" type="button" class="pdm-secondary-action" :disabled="saving" @click="$emit('back')">{{ backLabel || '返回主表' }}</button>
        <h2>{{ bulkContact ? '批量催办 · ' + items.length + ' 批' : row.supplier }}</h2>
        <p>{{ row.project }} · {{ row.projectName }} · {{ row.package }} · 图号 {{ row.drawing || '—' }} {{ row.revision }} · {{ row.name }} · {{ row.stage }}
          <span v-if="!bulkContact" :title="row.lotId"> · 原批次 {{ row.lotId.slice(0, 8) }}</span>
          <strong v-if="row.nodeLate" class="supply-detail-danger">卡在 {{ row.node }}（已过计划）</strong>
        </p>
      </div>
      <button v-if="!bulkContact" type="button" class="pdm-secondary-action" :disabled="loading || saving" @click="load()">刷新详情</button>
    </header>
    <nav v-if="!bulkContact" class="pdm-tabs supply-detail-tabs" aria-label="外协跟单详情">
      <button v-for="tab in visibleTabs" :key="tab" type="button" :aria-current="tab === activeTab ? 'page' : undefined"
        :disabled="saving" @click="selectTab(tab)">{{ tab }}</button>
    </nav>
    <p v-if="loadError" role="alert" class="supply-detail-danger">{{ loadError }}</p>
    <p v-else-if="loading" role="status">正在读取外协跟单详情…</p>
    <p v-if="message" role="alert" class="supply-detail-danger">{{ message }}</p>
    <p v-if="success" role="status">{{ success }}</p>

    <form v-if="bulkContact" class="supply-editor" @submit.prevent="saveContact()">
      <label>催办方式<select v-model="draft.channel"><option v-for="option in board.channels" :key="option">{{ option }}</option></select></label>
      <label>对方<input v-model="draft.contact" maxlength="60"></label>
      <label>确认日期<PdmDatePicker v-model="draft.contactConfirmed" type="date" value-format="YYYY-MM-DD" /></label>
      <label>下次跟进<PdmDatePicker v-model="draft.next" type="date" value-format="YYYY-MM-DD" /></label>
      <label>催办内容<input v-model="draft.contactText" required maxlength="500"></label>
      <button :disabled="saving" data-pdm-primary>留下记录</button>
    </form>

    <template v-else-if="activeTab === '物料'">
      <form class="supply-fields" @submit.prevent="saveMaterial">
        <fieldset class="supply-field-group">
          <legend>物料标识</legend>
          <div class="supply-field-grid">
            <label class="supply-field-wide">物料编码<input :value="row.materialCode" readonly></label>
            <label class="supply-field-wide">图号<input :value="row.drawing" :title="row.drawing" readonly></label>
            <label class="supply-field-wide">名称<input :value="row.name" :title="row.name" readonly></label>
            <label class="supply-field-wide">图纸版本<input :value="row.revision" :title="row.revision" readonly></label>
          </div>
        </fieldset>
        <fieldset class="supply-field-group">
          <legend>规格与数量</legend>
          <div class="supply-field-grid">
            <label class="supply-field-wide">规格<input :value="loaded?.specification || ''" :title="loaded?.specification || undefined" readonly></label>
            <label class="supply-field-wide">材质<input :value="loaded?.material || ''" readonly></label>
            <label>外协数量<input :value="row.quantity" readonly></label>
            <label>单位<input :value="unit" readonly></label>
          </div>
        </fieldset>
        <fieldset class="supply-field-group">
          <legend>跟单设置</legend>
          <div class="supply-field-grid">
            <label class="supply-field-wide">采购类别<select v-model="draft.category" :disabled="!canEdit">
              <option v-for="entry in Object.keys(board.templates).filter(key => !key.startsWith('加急-'))" :key="entry">{{ entry }}</option>
            </select></label>
            <label class="supply-field-wide">影响环节<input v-model="draft.impactStage" list="supply-impact-stages" maxlength="30" :readonly="!canEdit">
              <datalist id="supply-impact-stages"><option v-for="option in loaded?.impactStages" :key="option" :value="option" /></datalist>
            </label>
            <label>模块行位<input v-model="draft.modulePosition" maxlength="80" :readonly="!canEdit"></label>
            <label>分管人员<input :value="row.ownerName" :title="row.ownerName" readonly></label>
            <div v-if="canEdit" class="supply-form-footer supply-field-wide"><button :disabled="saving" data-pdm-primary>保存物料</button></div>
          </div>
        </fieldset>
      </form>
    </template>

    <template v-else-if="activeTab === '工序节点'">
      <div class="supply-editor">
        <button v-if="showGenerate" data-pdm-primary :disabled="saving" @click="generate">按类别生成节点计划</button>
        <button v-if="canEdit && row.pending" data-pdm-primary :disabled="saving || !nodes.length" @click="saveNodes">保存节点日期</button>
        <span>类别 {{ draft.category }} · 图纸下发 {{ printable(loaded?.drawingIssuedOn) }} · 承诺交期 {{ printable(row.promise) }}</span>
      </div>
      <SupplyDetailTable :columns="['序号','节点','计划日期','实际日期']" :empty="!nodes.length" :min-width="540">
        <tr v-for="(node, index) in nodes" :key="index">
          <td>{{ index + 1 }}</td><td>{{ node.name }}</td>
          <td><PdmDatePicker v-model="node.planned" :aria-label="node.name + '计划日期'" type="date" value-format="YYYY-MM-DD"
            :disabled="!canEdit || !row.pending || !!row.log.nodes.find(n => n.name === node.name)?.actual" /></td>
          <td><PdmDatePicker v-model="node.actual" :aria-label="node.name + '实际日期'" type="date" value-format="YYYY-MM-DD"
            :disabled="!canEdit || !row.pending || !!row.log.nodes.find(n => n.name === node.name)?.actual" /></td>
        </tr>
      </SupplyDetailTable>
    </template>

    <template v-else-if="activeTab === '分批交付'">
      <p>分配 {{ row.quantity }} · 已发 {{ row.delivered }} · 已到 {{ received }} · 合格 {{ row.qualified }}<template v-if="row.conceded"> · 让步 {{ row.conceded }}</template> · 剩余首交 {{ Math.max(0, row.quantity - row.delivered) }} {{ unit }}</p>
      <div class="supply-editor">
        <button v-if="canDeliver && row.pending" data-pdm-primary @click="operation = 'delivery'">添加交货</button>
        <button v-if="canDeliver && row.returning" class="pdm-secondary-action" @click="selectTab('返工记录'); operation = 'delivery'">重新交货</button>
      </div>
      <SupplyDetailTable :columns="['流水','发货日期','到货日期','已发数量','已到数量','普通合格','让步接收','备注']" :empty="!deliveries.length" :min-width="820">
        <tr v-for="(event, index) in deliveries" :key="index"><td>{{ trace.movement(event) }}</td>
          <td>{{ event.kind === 'ExternalDelivered' || event.kind === 'ReworkDelivered' ? event.date : '—' }}</td>
          <td>{{ event.kind === 'QualityReceived' || event.kind === 'ReworkReceived' ? event.date : '—' }}</td>
          <td>{{ event.kind === 'ExternalDelivered' || event.kind === 'ReworkDelivered' ? event.quantity : '—' }}</td>
          <td>{{ event.kind === 'QualityReceived' || event.kind === 'ReworkReceived' ? event.quantity : '—' }}</td>
          <td>{{ event.kind === 'Pass' && !event.disposition ? event.quantity : '—' }}</td>
          <td>{{ event.disposition === 'ConcessionAccepted' ? event.quantity : '—' }}</td>
          <td>{{ printable(event.reason) }}</td>
        </tr>
      </SupplyDetailTable>
    </template>

    <template v-else-if="activeTab === '交期留痕'">
      <p>原承诺 {{ printable(row.log.original) }} · 最新承诺 {{ printable(row.promise) }} · 改期 {{ promises.filter(e => e.kind === 'Promise' && e.before).length }} 次</p>
      <form v-if="canEdit && canAssign && row.canPromise" class="supply-editor" @submit.prevent="savePromise()">
        <label>最新承诺交期<PdmDatePicker v-model="draft.due" type="date" value-format="YYYY-MM-DD" /></label>
        <label>改期原因<input v-model="draft.dueReason" required maxlength="500"></label>
        <label>供应商确认人<input v-model="draft.duePerson" maxlength="60"></label>
        <label>确认日期<PdmDatePicker v-model="draft.dueConfirmed" type="date" value-format="YYYY-MM-DD" /></label>
        <button :disabled="saving" data-pdm-primary>记录改期</button>
      </form>
      <SupplyDetailTable :columns="['范围','原日期','新日期','原因','确认人','确认时间','记录人']" :empty="!promises.length" :min-width="810">
        <tr v-for="entry in promises" :key="entry.requestId">
          <td>{{ trace.title(entry) || '首交承诺' }}</td><td>{{ printable(entry.before) }}</td><td>{{ printable(entry.after) }}</td>
          <td>{{ entry.text }}</td><td>{{ printable(entry.counterparty) }}</td><td>{{ printable(entry.confirmedOn) }}</td><td>{{ label(entry.actor) }}</td>
        </tr>
      </SupplyDetailTable>
    </template>

    <template v-else-if="activeTab === '催办记录'">
      <form v-if="canEdit && row.pending" class="supply-editor" @submit.prevent="saveContact()">
        <label>方式<select v-model="draft.channel"><option v-for="option in board.channels" :key="option">{{ option }}</option></select></label>
        <label>对方<input v-model="draft.contact" maxlength="60"></label>
        <label>确认日期<PdmDatePicker v-model="draft.contactConfirmed" type="date" value-format="YYYY-MM-DD" /></label>
        <label>内容<input v-model="draft.contactText" required maxlength="500"></label>
        <label>下次跟进<PdmDatePicker v-model="draft.next" type="date" value-format="YYYY-MM-DD" /></label>
        <button :disabled="saving" data-pdm-primary>留下记录</button>
      </form>
      <SupplyDetailTable :columns="['范围','确认日期','方式','对方','内容','下次跟进','记录人']" :empty="!contacts.length" :min-width="850">
        <tr v-for="entry in contacts" :key="entry.requestId"><td>{{ trace.title(entry) || '首交' }}</td><td>{{ printable(entry.confirmedOn) }}</td>
          <td>{{ printable(entry.channel) }}</td><td>{{ printable(entry.counterparty) }}</td><td>{{ entry.text }}</td><td>{{ printable(entry.next) }}</td><td>{{ label(entry.actor) }}</td></tr>
      </SupplyDetailTable>
      <button v-if="loaded && can(permission.evidence) && !preloaded" type="button" class="pdm-text-action" :disabled="saving || loading"
        @click="emit('visits')">全部记录与月度统计</button>
      <ProductionSupplyEvidence v-if="loaded && can(permission.evidence)" mode="visits" :details="loaded" :row="row" :token="token" :focus-visit="focusVisit"
        :editable="canEdit && can(permission.editEvidence)" :saving="saving || loading" :commit="submitDetail" :perform="perform" />
    </template>

    <template v-else-if="activeTab === '异常'">
      <form v-if="canEdit" class="supply-editor" @submit.prevent="saveIssue">
        <label>异常类型<select v-model="draft.issueType" required><option value="">请选择</option><option v-for="option in loaded?.issueTypes" :key="option">{{ option }}</option></select></label>
        <label>责任方<select v-model="draft.party" required><option value="">请选择</option><option v-for="option in loaded?.parties" :key="option">{{ option }}</option></select></label>
        <label>临时措施<input v-model="draft.measure" required maxlength="500"></label>
        <label>解决方案<input v-model="draft.solution" maxlength="500"></label>
        <label>预计恢复<PdmDatePicker v-model="draft.recover" type="date" value-format="YYYY-MM-DD" /></label>
        <label class="supply-check"><input type="checkbox" v-model="draft.escalated">升级</label>
        <button :disabled="saving" data-pdm-primary>登记异常</button>
      </form>
      <SupplyDetailTable :columns="['类型','责任方','临时措施','解决方案','预计恢复','升级','状态','操作']" :empty="!issues.length" :min-width="900">
        <tr v-for="issue in issues" :key="issue.entry.requestId"><td>{{ printable(issue.entry.issueType) }}</td>
          <td>{{ printable(issue.entry.party) }}</td><td>{{ issue.entry.text }}</td><td>{{ printable(issue.closed?.text || issue.entry.solution) }}</td>
          <td>{{ printable(issue.entry.next) }}</td><td>{{ issue.entry.escalated ? '是' : '否' }}</td><td>{{ issue.closed ? '已关闭' : '待处理' }}</td>
          <td><button v-if="canEdit && !issue.closed" class="pdm-text-action" @click="draft.closing = issue.entry.requestId; draft.closeNote = issue.entry.solution || ''">关闭异常</button></td>
        </tr>
      </SupplyDetailTable>
      <form v-if="draft.closing" class="supply-editor" @submit.prevent="closeIssue">
        <label>解决措施<input v-model="draft.closeNote" maxlength="500" required></label>
        <button data-pdm-primary :disabled="saving">确认关闭</button><button type="button" class="pdm-secondary-action" @click="draft.closing = ''">取消</button>
      </form>
    </template>

    <template v-else-if="activeTab === '变更'">
      <p>{{ row.changeReason || '正式版次、数量和交期变更在接图分配办理。' }}</p>
      <form v-if="canEdit && can(permission.change)" class="supply-editor" @submit.prevent="registerChange">
        <label>ECN／图纸变更号<input v-model="draft.number" maxlength="80" required></label>
        <label v-if="can(permission.editPrice)">新价格<input v-model="draft.proposedPrice" type="number" min="0" step="0.000001"></label>
        <label>新数量<input v-model="draft.proposedQuantity" type="number" min="0" step="0.000001"></label>
        <label>新交期<PdmDatePicker v-model="draft.proposedPromise" type="date" value-format="YYYY-MM-DD" /></label>
        <label>说明<input v-model="draft.changeNote" maxlength="500" required></label>
        <button :disabled="saving" data-pdm-primary>登记变更</button>
      </form>
      <SupplyDetailTable :columns="['变更号','说明', ...(can(permission.price) ? ['影响价格'] : []),'影响数量','影响交期','时间']" :empty="!changes.length" :min-width="640">
        <tr v-for="entry in changes" :key="entry.requestId">
          <td>{{ entry.change?.number }}</td><td>{{ entry.text }}</td>
          <td v-if="can(permission.price)">{{ priceImpacts.get(entry.requestId) ?? '—' }}</td>
          <td>{{ impact(entry.change?.previousQuantity, entry.change?.proposedQuantity) }}</td>
          <td>{{ impact(entry.change?.previousPromise, entry.change?.proposedPromise) }}</td>
          <td>{{ time(entry.at) }}</td>
        </tr>
      </SupplyDetailTable>
      <details v-for="archive in row.archives" :key="archive.at"><summary>改派前 · {{ archive.supplier }} · {{ time(archive.at) }}</summary>
        <p v-for="entry in archive.log.entries" :key="entry.requestId">{{ entry.text }}</p>
      </details>
    </template>

    <template v-else-if="activeTab === '质检'">
      <p>已收 {{ received }} · 普通合格 {{ row.qualified }} · 让步接收 {{ row.conceded ?? 0 }} {{ unit }}</p>
      <div v-if="can('production.inspect')" class="supply-editor">
        <button v-if="loaded?.firstReceipt" class="pdm-secondary-action" @click="operation = 'receipt'">质量收货</button>
        <button v-if="loaded?.firstInspection" class="pdm-secondary-action" @click="operation = 'inspection'">登记质检</button>
        <button v-if="row.rework?.toReceive" class="pdm-secondary-action" @click="operation = 'receiptAgain'">重新收货</button>
        <button v-if="row.rework?.toInspect" class="pdm-secondary-action" @click="operation = 'recheck'">复检</button>
      </div>
      <SupplyDetailTable :columns="['结果','本次数量','不良数量','说明','经办人','时间']" :empty="!inspections.length" :min-width="690">
        <tr v-for="(event, i) in inspections" :key="i">
          <td>{{ trace.movement(event) }}</td><td>{{ event.quantity }}</td>
          <td>{{ event.disposition || ['Rework','Scrap','StageScrap'].includes(event.kind) ? event.quantity : event.kind === 'Pass' ? '0' : '—' }}</td>
          <td>{{ printable(event.reason) }}</td><td>{{ printable(event.operator) }}</td><td>{{ event.occurredAt ? time(event.occurredAt) : event.date }}</td>
        </tr>
      </SupplyDetailTable>
    </template>

    <template v-else-if="activeTab === '返工记录'">
      <template v-if="row.rework">
        <p>原批次 {{ row.lotId.slice(0, 8) }} · 返工及退货 {{ row.rework.count }} 次 · 待重交 {{ row.rework.toDeliver }} · 待重收 {{ row.rework.toReceive }} · 待复检 {{ row.rework.toInspect }}</p>
        <p v-if="row.rework.reason">最近退回原因 {{ row.rework.reason }}</p>
        <div v-if="row.returning" class="supply-editor">
          <button v-if="canEdit && canAssign && row.rework.canPromise" class="pdm-secondary-action" @click="reworkCommand = 'ReworkPromise'; operation = ''">返工交期</button>
          <button v-if="canEdit" class="pdm-secondary-action" @click="reworkCommand = 'ReworkContact'; operation = ''">返工催办</button>
          <button v-if="canDeliver" data-pdm-primary @click="operation = 'delivery'; reworkCommand = ''">重新交货</button>
        </div>
        <form v-if="reworkCommand === 'ReworkPromise'" class="supply-editor" @submit.prevent="savePromise(true)">
          <label>返工承诺日期<PdmDatePicker v-model="draft.due" type="date" value-format="YYYY-MM-DD" /></label>
          <label>办理内容<input v-model="draft.dueReason" required maxlength="500"></label>
          <label>供应商确认人<input v-model="draft.duePerson" maxlength="60"></label>
          <label>确认日期<PdmDatePicker v-model="draft.dueConfirmed" type="date" value-format="YYYY-MM-DD" /></label>
          <button :disabled="saving" data-pdm-primary>保存</button>
          <button type="button" class="pdm-secondary-action" @click="reworkCommand = ''">取消</button>
        </form>
        <form v-if="reworkCommand === 'ReworkContact'" class="supply-editor" @submit.prevent="saveContact(true)">
          <label>催办方式<select v-model="draft.channel"><option v-for="option in board.channels" :key="option">{{ option }}</option></select></label>
          <label>对方<input v-model="draft.contact" maxlength="60"></label>
          <label>确认日期<PdmDatePicker v-model="draft.contactConfirmed" type="date" value-format="YYYY-MM-DD" /></label>
          <label>办理内容<input v-model="draft.contactText" required maxlength="500"></label>
          <label>下次跟进<PdmDatePicker v-model="draft.next" type="date" value-format="YYYY-MM-DD" /></label>
          <button :disabled="saving" data-pdm-primary>保存</button>
          <button type="button" class="pdm-secondary-action" @click="reworkCommand = ''">取消</button>
        </form>
      </template>
      <p v-if="!trace.groups.length" class="pdm-empty-info">暂无本批次返工记录</p>
      <details v-for="(round, index) in trace.groups" :key="row.lotId + round.id" class="supply-round" :open="index < 2">
        <summary><strong>{{ round.title }}</strong><template v-if="round.id">　返工交期 {{ printable(round.promise) }}　催办 {{ round.contacts }} 次
          <template v-if="round.steps.length">　最近记录 {{ trace.movement(round.steps[round.steps.length - 1]!, round) }}</template>
        </template></summary>
        <p v-if="!round.id">以下记录无法唯一对应到某轮返工，保留原始明细。</p>
        <div v-for="(event, i) in round.returns" :key="'return' + i" class="supply-detail-line"><strong>{{ trace.movement(event, round) }}</strong>
          {{ event.date }} · {{ event.quantity }} {{ unit }} · {{ event.operator || '姓名待补充' }}
          <div>不合格原因 {{ printable(event.reason) }}</div></div>
        <ProductionSupplyEntry v-for="entry in round.entries" :key="entry.requestId" :entry="entry" :label="entry.kind === 'ReworkContact' ? '返工催办' : '返工交期'" />
        <div v-for="(event, i) in round.steps" :key="'step' + i" class="supply-detail-line"><strong>{{ trace.movement(event, round) }}</strong>
          {{ event.date }} · {{ event.quantity }} {{ unit }} · {{ event.operator || '姓名待补充' }}
          <div v-if="event.reason">{{ event.reason }}</div></div>
      </details>
    </template>

    <ProductionSupplyCommercial v-else-if="activeTab === '价格' && loaded?.commercial" :commercial="loaded.commercial"
      :statuses="loaded.priceStatuses" :tax-modes="loaded.taxModes" :payment-types="loaded.paymentTypes"
      :can-edit="canEdit && can(permission.editPrice)" :can-register="canEdit && can(permission.settlement)"
      :saving="saving || loading" :commit="submitDetail" />
    <ProductionSupplyEvidence v-else-if="activeTab === '附件' && loaded && can(permission.evidence)" mode="files" :details="loaded"
      :row="row" :token="token" :editable="canEdit && can(permission.editEvidence)" :saving="saving || loading" :commit="submitDetail" :perform="perform" />

    <ProductionLotAction v-if="loaded && operationKinds.length && (activeTab === '质检' ? can('production.inspect') :
      canAssign && (activeTab === '分批交付' ? row.pending : row.returning))"
      :key="activeTab + operation" :token="token" :username="username" :release-id="row.releaseId" :lot-id="row.lotId"
      :kinds="operationKinds" :reinspection="operation === 'recheck'" @updated="movementUpdated" />
  </section>
</template>

<style src="../styles/production-supply-detail.css"></style>
