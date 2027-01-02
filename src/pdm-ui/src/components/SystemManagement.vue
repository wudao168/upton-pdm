<script setup lang="ts">
import { computed, defineAsyncComponent, ref, watch } from 'vue'
import { rememberedTab } from '../pagePreference'
import { productionSettingsLabel, systemManagementTabs, type SystemTab } from '../navigationAccess'
import AuditLog from './AuditLog.vue'
import ClientLogManagement from './ClientLogManagement.vue'
import LoginSecuritySettings from './LoginSecuritySettings.vue'
import NotificationReminderSettings from './NotificationReminderSettings.vue'
import MaterialReminderSettings from './MaterialReminderSettings.vue'
import WorkflowNotificationSettings from './WorkflowNotificationSettings.vue'
import U9IntegrationManagement from './U9IntegrationManagement.vue'
import StorageSettings from './StorageSettings.vue'
import AiProviderSettings from './AiProviderSettings.vue'
import DingTalkSettings from './DingTalkSettings.vue'
import StockedMaterialSettings from './StockedMaterialSettings.vue'
import PurchaseCostSettings from './PurchaseCostSettings.vue'
import ApprovalWorkflowSettings from './ApprovalWorkflowSettings.vue'
import FolderTemplateSettings from './FolderTemplateSettings.vue'
import UserSettings from './UserSettings.vue'
import PermissionCenter from './PermissionCenter.vue'
import ProductionTrackingSettings from './ProductionTrackingSettings.vue'
import ProductionScanSettings from './ProductionScanSettings.vue'
import { ElMessage } from '../statusMessage'
import type { AuditEntry, CreateRoleInput, CrmConnectionTestResult, CrmCustomerSyncResult, CrmIntegrationSettings, EquipmentTypeDefinition, OrganizationDirectory, OrganizationUnit, PdmCustomer, PdmSystemSettings, PdmUser, ProjectFolderTemplateNode, ProjectNumberingOptions, ProjectOrganization, RolePermissionDirectory, SaveOrganizationUnitInput, SavePdmUserInput, SaveProjectOrganizationInput, UpdateCrmIntegrationInput } from '../types'

const props = withDefaults(defineProps<{
  active?: boolean
  drawingConversionRequest?: number
  token: string
  customers: PdmCustomer[]
  crmIntegrationSettings: CrmIntegrationSettings
  settings: PdmSystemSettings
  equipmentTypes: EquipmentTypeDefinition[]
  numberingOptions: ProjectNumberingOptions
  organizationDirectory: OrganizationDirectory
  rolePermissionDirectory: RolePermissionDirectory
  activeOrganizationId: string
  companyId?: string
  permissions: string[]
  currentUsername: string
  projectId?: string
  administrator?: boolean
  platformAdministrator: boolean
  auditEntries: AuditEntry[]
  folderTemplate: ProjectFolderTemplateNode[]
  pending: boolean
  onSaveCrmIntegrationSettings: (input: UpdateCrmIntegrationInput) => Promise<CrmIntegrationSettings>
  onTestCrmIntegration: () => Promise<CrmConnectionTestResult>
  onSyncCrmCustomers: () => Promise<CrmCustomerSyncResult>
  onSaveSettings: (settings: PdmSystemSettings) => Promise<PdmSystemSettings>
  onSetEquipmentTypesActive?: (codes: number[], isActive: boolean) => Promise<void>
  onSaveEquipmentType: (input: EquipmentTypeDefinition) => Promise<EquipmentTypeDefinition>
  onUpdateCounters: (organizationId: string, currentProjectSequence: number, currentSerialSequence: number) => Promise<ProjectNumberingOptions>
  onSaveOrganization: (input: SaveProjectOrganizationInput) => Promise<ProjectOrganization>
  onSaveUnit: (input: SaveOrganizationUnitInput) => Promise<OrganizationUnit>
  onDeleteUnit?: (unitId: string) => Promise<void>
  onUpdateMemberships: (username: string, unitIds: string[], primaryUnitId: string | null) => Promise<OrganizationDirectory>
  onUpdateManagers: (unitId: string, primaryManager: string, collaborativeManagers: string[]) => Promise<OrganizationDirectory>
  onSaveUser: (input: SavePdmUserInput, creating: boolean) => Promise<PdmUser>
  onResetUserPassword: (username: string) => Promise<PdmUser>
  onDeactivateUser: (username: string) => Promise<void>
  onDeleteUser: (username: string, detachUnitIds?: string[]) => Promise<void>
  onSaveFolderTemplate: (nodes: ProjectFolderTemplateNode[]) => Promise<ProjectFolderTemplateNode[]>
  onUpdateRolePermissions: (role: string, permissions: string[]) => Promise<RolePermissionDirectory>
  onCreateRole: (input: CreateRoleInput) => Promise<RolePermissionDirectory>
  onDeleteRole: (role: string) => Promise<RolePermissionDirectory>
}>(), { active: true })
defineEmits<{ refreshAudit: []; updateActiveOrganizationId: [organizationId: string]; workHoursSettingsChanged: []; notificationRemindersChanged: [] }>()

const WorkHoursSettings = defineAsyncComponent(() => import('./WorkHoursSettings.vue'))
const workHoursSettings = ref<{ canLeave(): boolean }>()
const activeTab = rememberedTab<SystemTab>('system.tab', 'u9', systemManagementTabs(() => true))
const hasPermission = (code: string) => props.permissions.includes(code)
const availableTabs = computed(() => systemManagementTabs(hasPermission))
const reminderTabs = computed(() => [
  { code: 'types', name: '通知类型' },
  { code: 'unreleased', name: '未发布物料' },
  ...(hasPermission('settings.storage.manage') ? [{ code: 'workflow', name: '完成时抄送' }, { code: 'dingtalk', name: '钉钉群通知' }] : []),
  ...(hasPermission('stock.settings.manage') ? [{ code: 'stock', name: '低库存提醒' }] : []),
  ...(availableTabs.value.includes('work-hours') ? [{ code: 'hours', name: '工时提醒' }] : []),
])
const reminderTab = ref('types')
watch(reminderTabs, tabs => { if (!tabs.some(tab => tab.code === reminderTab.value)) reminderTab.value = 'types' })
watch(availableTabs, tabs => { if (!tabs.includes(activeTab.value)) activeTab.value = tabs[0] ?? 'users' }, { immediate: true })
function canLeave() {
  if (workHoursSettings.value?.canLeave() !== false) return true
  ElMessage.warning('请先保存或取消工时设置中的修改。')
  return false
}
function selectTab(tab: SystemTab) {
  if (tab !== activeTab.value && canLeave()) activeTab.value = tab
}
const storageConversionRequest = ref(0)
watch(() => props.drawingConversionRequest, request => {
  if (request && availableTabs.value.includes('settings') && canLeave()) {
    storageConversionRequest.value = request
    activeTab.value = 'settings'
  }
}, { immediate: true })
defineExpose({ canLeave })
</script>

<template>
  <section class="pdm-admin-workspace" aria-label="系统管理">
    <header class="pdm-admin-header">
    <nav class="pdm-admin-tabs pdm-tabs" aria-label="系统管理功能">
      <button v-if="availableTabs.includes('u9')" type="button" :class="{ 'is-active': activeTab === 'u9' }" @click="selectTab('u9')">系统接口</button>
      <button v-if="availableTabs.includes('ai')" type="button" :class="{ 'is-active': activeTab === 'ai' }" @click="selectTab('ai')">AI服务</button>
      <button v-if="availableTabs.includes('users')" type="button" :class="{ 'is-active': activeTab === 'users' }" @click="selectTab('users')">用户设置</button>
      <button v-if="availableTabs.includes('settings')" type="button" :class="{ 'is-active': activeTab === 'settings' }" @click="selectTab('settings')">编号与存储</button>
      <button v-if="availableTabs.includes('approval')" type="button" :class="{ 'is-active': activeTab === 'approval' }" @click="selectTab('approval')">审批流程</button>
      <button v-if="availableTabs.includes('notification-reminders')" type="button" :class="{ 'is-active': activeTab === 'notification-reminders' }" @click="selectTab('notification-reminders')">消息提醒</button>
      <button v-if="availableTabs.includes('work-hours')" type="button" :class="{ 'is-active': activeTab === 'work-hours' }" @click="selectTab('work-hours')">工时设置</button>
      <button v-if="availableTabs.includes('production-scan')" type="button" :class="{ 'is-active': activeTab === 'production-scan' }" @click="selectTab('production-scan')">{{ productionSettingsLabel }}</button>
      <button v-if="availableTabs.includes('audit')" type="button" :class="{ 'is-active': activeTab === 'audit' }" @click="selectTab('audit')">全局审计</button>
      <button v-if="availableTabs.includes('client-logs')" type="button" :class="{ 'is-active': activeTab === 'client-logs' }" @click="selectTab('client-logs')">客户端日志</button>
      <button v-if="availableTabs.includes('login-security')" type="button" :class="{ 'is-active': activeTab === 'login-security' }" @click="selectTab('login-security')">登录安全</button>
      <button v-if="availableTabs.includes('system-info')" type="button" :class="{ 'is-active': activeTab === 'system-info' }" @click="selectTab('system-info')">系统信息</button>
    </nav>
    </header>
    <U9IntegrationManagement
      v-if="activeTab === 'u9'"
      :active="active"
      :token="token"
      :company-id="activeOrganizationId"
      :customers="customers"
      :customer-settings="crmIntegrationSettings"
      :pending="pending"
      :can-view-u9="hasPermission('settings.storage.manage') || hasPermission('settings.customer.manage')" :can-manage-base="hasPermission('settings.storage.manage')"
      :can-manage-customers="hasPermission('settings.customer.manage')"
      :on-save-customer-settings="onSaveCrmIntegrationSettings"
      :on-test-customer-connection="onTestCrmIntegration"
      :on-sync-customers="onSyncCrmCustomers"
    >
      <template v-if="hasPermission('stock.settings.manage')" #stocked-materials>
        <StockedMaterialSettings :key="activeOrganizationId" :token="token" :can-synchronize="hasPermission('stock.synchronize')" />
      </template>
      <template v-if="hasPermission('settings.purchase-cost.manage')" #purchase-cost="{ visible }">
        <PurchaseCostSettings :key="activeOrganizationId" :token="token" :active="visible && active" />
      </template>
      <template #dingtalk>
        <DingTalkSettings :key="activeOrganizationId" :token="token" />
      </template>
    </U9IntegrationManagement>
    <UserSettings v-else-if="activeTab === 'users'" :active="active" :directory="organizationDirectory" :role-directory="rolePermissionDirectory" :active-organization-id="activeOrganizationId" :token="token" :permissions="permissions" :current-username="currentUsername" :platform-administrator="platformAdministrator" :pending="pending" :on-save-user="onSaveUser" :on-reset-password="onResetUserPassword" :on-deactivate-user="onDeactivateUser" :on-delete-user="onDeleteUser" :on-save-role-permissions="onUpdateRolePermissions" :on-create-role="onCreateRole" :on-delete-role="onDeleteRole" :on-save-organization="onSaveOrganization" :on-save-unit="onSaveUnit" :on-delete-unit="onDeleteUnit" :on-update-memberships="onUpdateMemberships" :on-update-managers="onUpdateManagers" @update-active-organization-id="$emit('updateActiveOrganizationId', $event)">
      <template #permissions>
        <PermissionCenter :token="token" :company-id="activeOrganizationId" :roles="rolePermissionDirectory.roles" />
      </template>
    </UserSettings>
    <AiProviderSettings v-else-if="activeTab === 'ai'" :key="activeOrganizationId" :token="token" />
    <section v-else-if="activeTab === 'production-scan'" :key="activeOrganizationId" class="production-settings-layout">
      <ProductionTrackingSettings v-if="hasPermission('production.tracking.settings')" :token="token" />
      <ProductionScanSettings v-if="hasPermission('production.scan.manage')" :token="token" />
    </section>
    <WorkHoursSettings v-else-if="activeTab === 'work-hours' && availableTabs.includes('work-hours')" ref="workHoursSettings" :token="token" :company-id="companyId || activeOrganizationId" @changed="$emit('workHoursSettingsChanged')" />
    <StorageSettings :active="active" :administrator="administrator || platformAdministrator" v-else-if="activeTab === 'settings'" :settings="settings" :token="token" :company-id="activeOrganizationId" :equipment-types="equipmentTypes" :numbering-options="numberingOptions" :pending="pending" :on-save-settings="onSaveSettings" :on-save-equipment-type="onSaveEquipmentType" :on-set-equipment-types-active="onSetEquipmentTypesActive" :on-update-counters="onUpdateCounters" :can-manage-storage="hasPermission('settings.storage.manage')" :can-manage-folders="hasPermission('settings.folder.manage')" :drawing-conversion-request="storageConversionRequest">
      <template #folders>
        <FolderTemplateSettings :nodes="folderTemplate" :users="organizationDirectory.users" :roles="rolePermissionDirectory.roles" :pending="pending" :on-save="onSaveFolderTemplate" />
      </template>
    </StorageSettings>
    <ClientLogManagement v-else-if="activeTab === 'client-logs'" :key="activeOrganizationId" :token="token" />
    <LoginSecuritySettings v-else-if="activeTab === 'login-security'" :key="activeOrganizationId" :token="token" />
    <ApprovalWorkflowSettings v-else-if="activeTab === 'approval'" :token="token" :company-id="activeOrganizationId" :settings="settings" :directory="organizationDirectory" :roles="rolePermissionDirectory.roles" :pending="pending" :on-save="onSaveSettings" />
    <section v-else-if="activeTab === 'notification-reminders' && availableTabs.includes('notification-reminders')"
      class="pdm-panel notification-settings-panel" :key="companyId || activeOrganizationId" aria-label="公司消息提醒">
      <nav class="pdm-tabs" aria-label="消息提醒配置">
        <button v-for="tab in reminderTabs" :key="tab.code" type="button" :class="{ 'is-active': reminderTab === tab.code }"
          :aria-pressed="reminderTab === tab.code" @click="canLeave() && (reminderTab = tab.code)">{{ tab.name }}</button>
      </nav>
      <NotificationReminderSettings v-if="reminderTab === 'types'" :token="token" :company-id="companyId || activeOrganizationId"
        scope="company" @changed="$emit('notificationRemindersChanged')" />
      <MaterialReminderSettings v-else-if="reminderTab === 'unreleased'" :token="token" :company-id="companyId || activeOrganizationId" />
      <template v-else-if="reminderTab === 'workflow' && hasPermission('settings.storage.manage')">
        <WorkflowNotificationSettings :token="token" :company-id="companyId || activeOrganizationId"
          :directory="organizationDirectory" :roles="rolePermissionDirectory.roles" :active="active" />
        <button type="button" class="pdm-secondary-action" @click="selectTab('approval')">维护审批节点抄送</button>
      </template>
      <StockedMaterialSettings v-else-if="reminderTab === 'stock' && hasPermission('stock.settings.manage')"
        :token="token" reminders-only />
      <template v-else-if="reminderTab === 'hours' && availableTabs.includes('work-hours')">
        <p>缺填提醒按工作日和以下应填范围生成。可在工时管理中为指定人员暂停或手动提醒。</p>
        <WorkHoursSettings ref="workHoursSettings" :token="token" :company-id="companyId || activeOrganizationId"
          @changed="$emit('workHoursSettingsChanged')" />
      </template>
      <DingTalkSettings v-else-if="reminderTab === 'dingtalk' && hasPermission('settings.storage.manage')"
        :token="token" template-only />
    </section>
    <section v-else-if="activeTab === 'audit'" class="pdm-project-manager"><AuditLog :entries="auditEntries" title="全局操作记录" description="查看所有项目的存档、审批、发布和系统管理操作。" @refresh="$emit('refreshAudit')" /></section>
    <slot v-else-if="activeTab === 'system-info' && availableTabs.includes('system-info')" name="version" />
  </section>
</template>

<style scoped>
.production-settings-layout{display:flex;flex-direction:column;gap:var(--pdm-container-gap);flex:1;min-height:0;overflow:auto}
.production-settings-layout > .production-scan-settings{flex:1;min-height:0}
.notification-settings-panel { min-height: 0; overflow: auto; padding: 12px; }

.pdm-admin-header {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  flex: 0 0 auto;
  margin-bottom: var(--pdm-container-gap);
}
.pdm-admin-header > .pdm-admin-tabs {
  flex: 1 1 auto;
  min-width: 0;
  margin-block-end: 0 !important;
}
</style>
