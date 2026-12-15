<script setup lang="ts">
import { activeCompanyKey } from '../plmStorage'
import { sessionExpiredEvent } from '../plmProtocol'
import { computed, nextTick, onBeforeUnmount, onMounted, ref } from 'vue'
import ProductionOperationPanel from './ProductionOperationPanel.vue'
import ProductionCameraScanner from './ProductionCameraScanner.vue'
import { login, readProductionTrackingRelease, resolveProductionScan, listMaterialStockPlans, requestJson } from '../api'
import { productionRequestId, productionScanQuantityLabel, type ProductionReleaseRecord, type ProductionScanResult, type ProductionScanAction } from '../productionTracking'
import { u9UnitName } from '../u9Units'
import { refreshMaterialStockPlans, setMaterialStockContext } from '../materialStockPlans'
import { userErrorMessage } from '../userErrorMessage'
import { canRememberProductionScanCredentials, clearProductionScanCredentials, readProductionScanCredentials, saveProductionScanCredentials } from '../productionScanCredentials'
const username = ref(''), password = ref(''), token = ref('')
const rememberCredentials = ref(false), credentialsLoading = ref(true), credentialNotice = ref('')
const canRememberCredentials = canRememberProductionScanCredentials()
const scan = ref(''), scanInput = ref<HTMLInputElement | null>(null)
const cameraScanner = ref<InstanceType<typeof ProductionCameraScanner>>()
const candidates = ref<ProductionScanResult[]>([]), selected = ref<ProductionScanResult | null>(null)
const record = ref<ProductionReleaseRecord | null>(null), pending = ref(false), error = ref('')
const line = computed(() => record.value?.state.lines.find(item => item.id === selected.value?.lineId))
const permissions = ref<string[]>([])
const canInspect = computed(() => permissions.value.includes('production.mobile.use') && permissions.value.includes('production.inspect'))
const canAssemble = computed(() => permissions.value.includes('production.mobile.use') && permissions.value.includes('project.quality.assembly.self'))
type InspectionHandle = { destroy(): void }
type InspectionUI = { open(options: {
  kind: 'incoming' | 'assembly'; task?: object; api(path: string, method?: string, body?: object): Promise<unknown>;
  uuid: () => string; onClose(saved?: { issuePending: boolean }): void
}): InspectionHandle }
let inspection: InspectionHandle | undefined
function clearInspection() {
  inspection?.destroy()
  inspection = undefined
  permissions.value = []
}
async function inspect(kind: 'incoming' | 'assembly', task?: object) {
  if (pending.value || inspection || !(kind === 'incoming' ? canInspect.value : canAssemble.value)) return
  pending.value = true; error.value = ''
  const session = token.value
  try {
    const client = window as Window & { ProductionInspection?: InspectionUI }
    if (!client.ProductionInspection) {
      await new Promise<void>((resolve, reject) => {
        const script = document.createElement('script')
        script.src = './production-app/quality.js'
        script.onload = () => resolve()
        script.onerror = () => reject(new Error('无法加载检验表单，请刷新页面后重试。'))
        document.head.appendChild(script)
      })
    }
    if (session !== token.value) return
    if (!client.ProductionInspection) throw new Error('检验表单不可用，请刷新后重试。')
    inspection = client.ProductionInspection.open({
      kind, task, uuid: productionRequestId,
      api: (path, method = 'GET', body) => requestJson(path, { method, body: body && JSON.stringify(body) }, session),
      onClose(saved) {
        inspection = undefined
        if (saved) {
          selected.value = null; record.value = null; candidates.value = []; scan.value = ''
          void nextTick(() => scanInput.value?.focus())
        }
      },
    })
  } catch (cause) { error.value = userErrorMessage(cause instanceof Error ? cause.message : '') }
  finally { pending.value = false }
}
function inspectLot(action: ProductionScanAction, quantity: number) {
  const state = record.value?.state, lot = state?.lots.find(l => l.id === action.lotId)
  if (!state || !lot || !line.value) return
  void inspect('incoming', {
    ...action, quantity, projectId: state.projectId, projectCode: state.projectCode, route: lot.route,
    releasePackageId: state.releasePackageId, packageNumber: state.packageNumber, drawingNumber: line.value.drawingNumber,
    revision: line.value.displayRevision || line.value.revision, partName: line.value.name, unit: u9UnitName(line.value.unit)
  })
}
function expired() { clearInspection(); setMaterialStockContext(''); token.value = ''; selected.value = null; record.value = null; candidates.value = []; scan.value = ''; error.value = '登录已过期，请重新登录。'; void restoreCredentials() }
async function restoreCredentials() {
  credentialsLoading.value = true
  try {
    const saved = await readProductionScanCredentials()
    rememberCredentials.value = Boolean(saved)
    if (saved) { username.value = saved.username; password.value = saved.password }
  } catch { credentialNotice.value = '无法读取已保存的账号和密码，请重新输入。' }
  finally { credentialsLoading.value = false }
}
async function changeRememberCredentials() {
  credentialNotice.value = ''
  if (rememberCredentials.value) return
  credentialsLoading.value = true
  try { await clearProductionScanCredentials() }
  catch { credentialNotice.value = '清除已保存的账号和密码失败，请重试。' }
  finally { credentialsLoading.value = false }
}
onMounted(() => { window.addEventListener(sessionExpiredEvent, expired); void restoreCredentials() })
onBeforeUnmount(() => { clearInspection(); token.value = ''; window.removeEventListener(sessionExpiredEvent, expired) })
async function signIn() {
  if (pending.value || credentialsLoading.value) return
  pending.value = true; error.value = ''
  try {
    const session = await login(username.value, password.value)
    try {
      if (rememberCredentials.value) await saveProductionScanCredentials({ username: session.username, password: password.value })
      else await clearProductionScanCredentials()
    } catch { credentialNotice.value = '已登录，但账号和密码未能保存，请下次手动输入。' }
    token.value = session.accessToken; username.value = session.username; password.value = ''
    permissions.value = session.permissions || []
    if (session.activeCompanyId) window.localStorage.setItem(activeCompanyKey, session.activeCompanyId)
    setMaterialStockContext(JSON.stringify([session.username, session.activeCompanyId]))
    void refreshMaterialStockPlans(() => listMaterialStockPlans(token.value))
    await nextTick(); scanInput.value?.focus()
  } catch (cause) { error.value = userErrorMessage(cause instanceof Error ? cause.message : '') }
  finally { pending.value = false }
}
async function lookup() {
  if (!scan.value.trim() || pending.value) return
  pending.value = true; error.value = ''; selected.value = null; record.value = null
  try {
    candidates.value = await resolveProductionScan(scan.value.trim(), token.value)
    if (!candidates.value.length) error.value = '未找到可查看的生产任务，请核对二维码、铭牌序列号及所属公司。'
    else if (candidates.value.length === 1) await choose(candidates.value[0])
  } catch (cause) { error.value = userErrorMessage(cause instanceof Error ? cause.message : '') }
  finally { pending.value = false }
}
async function choose(value: ProductionScanResult) {
  pending.value = true; error.value = ''
  try { record.value = await readProductionTrackingRelease(value.releasePackageId, token.value); selected.value = value; candidates.value = [] }
  catch (cause) { error.value = userErrorMessage(cause instanceof Error ? cause.message : '') }
  finally { pending.value = false }
}
function cameraDecoded(code: string) { scan.value = code; void lookup() }
</script>

<template>
  <main class="production-scan-page" aria-label="生产现场扫码">
    <header><strong>UPLM · 生产现场扫码</strong><div v-if="token" class="production-scan-page__header-actions"><button type="button" :disabled="pending" @click="cameraScanner?.openSettings()">扫码设置</button><button type="button" @click="expired">退出</button></div></header>
    <p v-if="error" role="alert" class="production-scan-page__error">{{ error }}</p>
    <p v-if="credentialNotice" role="status" class="production-scan-page__notice">{{ credentialNotice }}</p>

    <form v-if="!token" class="production-scan-page__login" @submit.prevent="signIn">
      <h1>登录生产现场</h1>
      <label>账号<input v-model="username" autocomplete="username" :disabled="pending || credentialsLoading" required></label>
      <label>密码<input v-model="password" type="password" autocomplete="current-password" :disabled="pending || credentialsLoading" required></label>
      <label class="production-scan-page__remember"><input v-model="rememberCredentials" type="checkbox" :disabled="!canRememberCredentials || pending || credentialsLoading" @change="changeRememberCredentials">记住账号和密码</label>
      <small v-if="!canRememberCredentials">请使用 HTTPS 地址记住账号和密码。</small>
      <button type="submit" :disabled="pending || credentialsLoading">登录</button>
    </form>
    <template v-else><form class="production-scan-page__scan" @submit.prevent="lookup"><label for="production-scan-code">扫描图纸／铭牌／批次流转卡</label><div class="production-scan-page__code"><input id="production-scan-code" ref="scanInput" v-model="scan" placeholder="请扫码或输入二维码内容" autocomplete="off"><button type="submit" :disabled="pending">{{ pending ? '定位中…' : '定位' }}</button></div><ProductionCameraScanner ref="cameraScanner" :disabled="pending" @decoded="cameraDecoded" /></form>
      <div v-if="canInspect || canAssemble" class="production-scan-page__quality">
        <button v-if="canInspect" type="button" :disabled="pending" @click="inspect('incoming')">来料检验</button>
        <button v-if="canAssemble" type="button" :disabled="pending" @click="inspect('assembly')">装配自检</button>
      </div>
      <section v-if="candidates.length > 1" class="production-scan-page__choices"><h2>请选择发布包与批次</h2><button v-for="item in candidates" :key="`${item.releasePackageId}-${item.lineId}-${item.lotId}`" type="button" @click="choose(item)">{{ item.packageNumber }} · {{ item.drawingNumber }} · {{ item.name }} · {{ item.revision }}<span v-if="productionScanQuantityLabel(item)"> · {{ productionScanQuantityLabel(item) }}</span></button></section>
      <section v-if="selected && record && line" class="production-scan-page__task"><h1 v-stocked-material="line.materialCode">{{ line.name }} <small>{{ line.revision }}</small></h1><p>{{ record.state.projectCode }} · {{ record.state.packageNumber }} · {{ line.drawingNumber }}</p>
        <ProductionOperationPanel compact :token="token" :username="username" :record="record" :line-id="line.id" :preferred-lot-id="selected.lotId || undefined" :open-inspection="canInspect ? inspectLot : undefined" @updated="record = $event" @select-demand="choose" />
      </section>
    </template>
  </main>
</template>

<style scoped>
:global(html:has(.production-scan-page)),
:global(body:has(.production-scan-page)),
:global(#app:has(.production-scan-page)) {
  min-width: 0;
}
.production-scan-page{min-height:100dvh;box-sizing:border-box;background:var(--pdm-bg);color:var(--pdm-text);font:15px/1.45 "Microsoft YaHei",sans-serif;padding:0 14px 24px}.production-scan-page>header{height:54px;margin:0 -14px 16px;padding:0 16px;background:var(--pdm-sidebar);color:#fff;display:flex;align-items:center;justify-content:space-between}.production-scan-page>header button{color:#fff;border:1px solid var(--pdm-sidebar-text-soft);background:transparent;border-radius:5px;padding:6px 10px}.production-scan-page h1{font-size:20px;margin:0 0 8px}.production-scan-page h2{font-size:16px}.production-scan-page h1 small{font-size:14px;color:var(--pdm-text-soft)}.production-scan-page form,.production-scan-page section{background:var(--pdm-surface);border:1px solid var(--pdm-border);border-radius:8px;padding:16px;margin:12px auto;max-width:620px}.production-scan-page label{display:grid;gap:7px;margin:12px 0;font-weight:600}.production-scan-page input,.production-scan-page select{height:44px;box-sizing:border-box;border:1px solid var(--pdm-text-soft);border-radius:5px;padding:0 10px;font:inherit;background:var(--pdm-surface);color:var(--pdm-text);min-width:0;width:100%}.production-scan-page button{min-height:44px;border:0;border-radius:5px;padding:8px 15px;background:var(--pdm-theme-accent);color:#fff;font:inherit;font-weight:700}.production-scan-page button:disabled{opacity:.6}.production-scan-page__login button,.production-scan-page__actions>button{width:100%}.production-scan-page__code{display:flex;gap:8px}.production-scan-page__scan button{flex:none}.production-scan-page__choices{display:grid;gap:8px}.production-scan-page__choices button{text-align:left;background:var(--pdm-theme-accent-soft); color:var(--pdm-text);border:1px solid var(--pdm-theme-accent-border)}.production-scan-page__task>p{margin:4px 0 14px;color:var(--pdm-text-soft)}.production-scan-page__facts{display:grid;grid-template-columns:repeat(3,1fr);gap:6px}.production-scan-page__facts span{display:grid;gap:3px;background:var(--pdm-theme-accent-soft);padding:8px;border-radius:5px;font-size:12px}.production-scan-page__facts strong{font-size:16px}.production-scan-page__error,.production-scan-page__notice{max-width:620px;margin:8px auto;padding:10px;border-radius:6px}.production-scan-page__error{background:var(--pdm-danger-soft);color:var(--pdm-danger)}.production-scan-page__notice{background:var(--pdm-green-soft);color:var(--pdm-green)}
.production-scan-page{padding:0 10px 10px;font-size:14px}.production-scan-page>header{height:46px;margin:0 -10px 8px;padding:0 12px;gap:8px}.production-scan-page>header strong{font-size:14px;white-space:nowrap;min-width:0}.production-scan-page__header-actions{display:flex;gap:6px;flex:none}.production-scan-page>header button{min-height:32px;padding:4px 7px;font-size:13px}.production-scan-page form,.production-scan-page section{padding:12px;margin:8px auto}.production-scan-page label{gap:4px;margin:4px 0 6px;font-size:13px}.production-scan-page input,.production-scan-page select{height:38px;font-size:16px}.production-scan-page button{min-height:36px;padding:6px 10px;font-size:14px}.production-scan-page__task h1{font-size:18px;margin:0}.production-scan-page__task>p{margin:4px 0 8px;font-size:12px;overflow-wrap:anywhere}.production-scan-page :deep(.production-operation){font-size:13px;padding:0;margin:8px 0 0;border:0;border-radius:0;background:transparent}.production-scan-page :deep(.production-operation p){margin:6px 0}.production-scan-page :deep(.production-operation header button){min-height:28px;padding:4px 7px}.production-scan-page :deep(.production-operation fieldset){display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:4px 8px}.production-scan-page :deep(.production-operation label){margin:4px 0;gap:3px;font-weight:400}.production-scan-page :deep(.production-operation fieldset>p){grid-column:1/-1;margin:3px 0}.production-scan-page :deep(.production-operation input),.production-scan-page :deep(.production-operation select){height:36px;min-height:36px;font-size:16px}.production-scan-page :deep(.production-operation button){min-height:36px}.production-scan-page :deep(.production-operation form>button){width:100%;min-height:40px}.production-scan-page :deep(.production-operation__history),.production-scan-page :deep(.production-operation__controls){margin-top:6px;padding-top:6px}
.production-scan-page{height:100vh;height:100dvh;min-height:0;overflow-x:hidden;overflow-y:auto;-webkit-overflow-scrolling:touch}
.production-scan-page .production-scan-page__remember{display:flex;align-items:center;gap:6px;margin:10px 0;font-weight:400}.production-scan-page .production-scan-page__remember input{width:16px;height:16px;padding:0;flex:none}.production-scan-page__login>small{display:block;color:var(--pdm-text-soft);margin-bottom:8px;font-size:12px}
.production-scan-page__quality { display: flex; gap: 8px; margin: 8px auto; max-width: 620px; }
.production-scan-page__quality button { flex: 1; min-height: 44px; }
.production-scan-page > header,
.production-scan-page > header button { color: var(--pdm-sidebar-text); }

@media (max-width: 340px) {
  .production-scan-page > header {
    height: auto;
    min-height: 46px;
    padding-block: 6px;
    flex-wrap: wrap;
  }
  .production-scan-page > header strong { white-space: normal; }
  .production-scan-page__header-actions { flex-wrap: wrap; }
}
</style>
