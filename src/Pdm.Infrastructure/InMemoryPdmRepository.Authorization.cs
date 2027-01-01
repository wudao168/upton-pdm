using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryPdmRepository
{
    private AuthorizationSettings? authorizationSettings;
    public async Task<AuthorizationSettings> GetAuthorizationSettingsAsync(CancellationToken ct)
    {
        if (authorizationSettings is not null) return authorizationSettings;
        var migrated = AuthorizationMigration.PreserveLegacyPlatformUser(AuthorizationMigration.Create(await GetRolePermissionDirectoryAsync(ct), await GetProjectPermissionSettingsAsync(ct)), await ListUsersAsync(ct));
        lock (gate)
        {
            if (authorizationSettings is not null) return authorizationSettings;
            var defaults = AuthorizationMigration.EnableAiWebDefaults(AuthorizationMigration.EnableDingTalkSelfBindingDefaults(migrated));
            var upgraded =
                AuthorizationMigration.EnableHistoricalProjectImportDefaults(
                    AuthorizationMigration.EnableMaterialValidationDefaults(AuthorizationMigration.EnableDocumentReleaseDefaults(AuthorizationMigration.EnableUserManagementDefaults(defaults))));
            upgraded = AuthorizationMigration.EnableOriginalBudgetViewDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableBudgetSummaryAmountEditDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProjectBudgetExecutionEditDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableGalleryViewDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableGalleryPinDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableGalleryAssistantDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableOrganizationDeleteDefaults(upgraded);
            var unified = AuthorizationPolicy.BindRoles(AuthorizationMigration.EnableValidationPlanExportDefaults(upgraded));
            unified = AuthorizationMigration.UnifyDesignTools(unified);
            unified = AuthorizationMigration.EnableProcessInspectionDefaults(unified);
            unified = AuthorizationMigration.EnableApprovalNodePermissions(unified);
            unified = AuthorizationMigration.EnableIndependentStaffingDefaults(unified);
            unified = AuthorizationMigration.EnableProjectDingTalkBindingDefaults(unified);
            unified = AuthorizationMigration.EnableProjectDingTalkBindingAdministratorDefaults(unified);
            unified = AuthorizationMigration.EnableWorkHoursSettingsDefaults(unified);
            unified = AuthorizationMigration.EnableNotificationReminderDefaults(unified);
            unified = AuthorizationMigration.EnableProjectMemberTodoDefaults(unified);
            unified = AuthorizationMigration.EnableStockPurchaseCycleViewDefaults(unified);
            unified = AuthorizationMigration.EnableProjectApplicationPresalesDefaults(unified);
            unified = AuthorizationMigration.EnableProjectApplicationPresalesMaintenanceDefaults(unified);
            unified = AuthorizationMigration.EnableBudgetAdditionDefaults(unified);
            unified = AuthorizationMigration.EnableProjectManagerClaimDefaults(unified);
            unified = AuthorizationMigration.EnableProductCategoryDefaults(unified);
            unified = AuthorizationMigration.EnablePurchaseCostDefaults(unified);
            unified = AuthorizationMigration.EnableHistoricalBomSyncDefaults(unified);
            unified = AuthorizationMigration.EnableHistoricalBomDetailDefaults(unified);
            unified = AuthorizationMigration.EnableBomMasterApplyDefaults(unified);
            unified = AuthorizationMigration.EnableBudgetPurchaseCorrectionDefaults(unified);
            unified = AuthorizationMigration.EnableProcurementReturnDefaults(unified);
            unified = AuthorizationMigration.EnableBomPurchaseReleaseDefaults(unified);
            unified = AuthorizationMigration.EnableBomEntryOptionsDefaults(unified);
            unified = AuthorizationMigration.EnableProductionFlowControlDefaults(unified);
            unified = AuthorizationMigration.EnableProductionPackageControlDefaults(unified);
            unified = AuthorizationMigration.EnableProductionStatusViewDefaults(unified);
            unified = AuthorizationMigration.EnableSupplyFollowDefaults(unified);
            unified = AuthorizationMigration.EnableSelfBoardDefaults(unified);
            unified = AuthorizationMigration.EnableSupplyDetailDefaults(unified);
            unified = AuthorizationMigration.EnableProductionCenterViewDefaults(unified);
            unified = AuthorizationMigration.EnableWorkshopDefaults(unified);
            unified = AuthorizationMigration.EnableElectricalReleaseDefaults(unified);
            unified = AuthorizationMigration.EnableElectricalDrawingReleaseDefaults(unified);
            unified = AuthorizationMigration.EnableElectricalDrawingUploadDefaults(unified);
            unified = AuthorizationMigration.EnableElectricalApprovalDefaults(unified);
            unified = AuthorizationMigration.EnableSparePartPriceViewDefaults(unified);
            unified = AuthorizationMigration.EnableProjectApplicationBudgetDefaults(unified);
            unified = AuthorizationMigration.EnableProjectReportingDefaults(unified);
            unified = AuthorizationMigration.RetireGrrPermission(unified);
            unified = AuthorizationMigration.RetireProjectRiskPermissions(unified);
            unified = AuthorizationMigration.UnifyProductionLabelPermissions(unified);
            SyncAuthorizationRoles(migrated, unified);
            return authorizationSettings = unified;
        }
    }
    public Task<AuthorizationSettings> SaveAuthorizationSettingsAsync(AuthorizationSettings settings, long expectedRevision, CancellationToken ct, bool updateRoles = false)
    {
        lock (gate)
        {
            if (authorizationSettings?.Revision != expectedRevision) throw new PdmConflictException("权限配置已被其他人修改，请刷新后重新核对。");
            var existingSubjects = authorizationSettings.Assignments.Select(assignment => assignment.Username).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var availableUsers = users.Values.Select(user => user.Username).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (settings.Assignments.Any(assignment => !existingSubjects.Contains(assignment.Username) && !availableUsers.Contains(assignment.Username)))
                throw new PdmConflictException("授权人员已发生变化，请刷新人员列表后重新选择。");
            var next = (updateRoles ? AuthorizationPolicy.BindRoles(settings) : settings) with
            {
                Revision = expectedRevision + 1,
                RolesUnified = authorizationSettings.RolesUnified || updateRoles,
                ProjectDingTalkBindingDefaultsApplied = authorizationSettings.ProjectDingTalkBindingDefaultsApplied,
                ProjectDingTalkBindingAdministratorDefaultsApplied = authorizationSettings.ProjectDingTalkBindingAdministratorDefaultsApplied,
                DingTalkSelfBindingDefaultsApplied = authorizationSettings.DingTalkSelfBindingDefaultsApplied,
                AiWebDefaultsApplied = authorizationSettings.AiWebDefaultsApplied,
                UserManagementDefaultsApplied = authorizationSettings.UserManagementDefaultsApplied,
                DocumentReleaseDefaultsApplied = authorizationSettings.DocumentReleaseDefaultsApplied,
                MaterialValidationDefaultsApplied = authorizationSettings.MaterialValidationDefaultsApplied,
                HistoricalProjectImportDefaultsApplied = authorizationSettings.HistoricalProjectImportDefaultsApplied,
                HistoricalProjectImportPlanningDefaultsApplied = authorizationSettings.HistoricalProjectImportPlanningDefaultsApplied,
                OriginalBudgetViewDefaultsApplied = authorizationSettings.OriginalBudgetViewDefaultsApplied,
                BudgetSummaryAmountEditDefaultsApplied = authorizationSettings.BudgetSummaryAmountEditDefaultsApplied,
                ProjectBudgetExecutionEditDefaultsApplied = authorizationSettings.ProjectBudgetExecutionEditDefaultsApplied,
                GalleryViewDefaultsApplied = authorizationSettings.GalleryViewDefaultsApplied,
                GalleryPinDefaultsApplied = authorizationSettings.GalleryPinDefaultsApplied,
                GalleryAssistantDefaultsApplied = authorizationSettings.GalleryAssistantDefaultsApplied,
                OrganizationDeleteDefaultsApplied = authorizationSettings.OrganizationDeleteDefaultsApplied,
                GageDefaultsApplied = authorizationSettings.GageDefaultsApplied,
                DesignToolsUnifiedApplied = authorizationSettings.DesignToolsUnifiedApplied,
                ProcessInspectionDefaultsApplied = authorizationSettings.ProcessInspectionDefaultsApplied,
                ApprovalNodePermissionsApplied = authorizationSettings.ApprovalNodePermissionsApplied,
                IndependentStaffingApplied = authorizationSettings.IndependentStaffingApplied,
                ValidationPlanExportDefaultsApplied = authorizationSettings.ValidationPlanExportDefaultsApplied,
                WorkHoursSettingsDefaultsApplied = authorizationSettings.WorkHoursSettingsDefaultsApplied,
                NotificationReminderDefaultsApplied = authorizationSettings.NotificationReminderDefaultsApplied,
                ProjectMemberTodoDefaultsApplied = authorizationSettings.ProjectMemberTodoDefaultsApplied,
                StockPurchaseCycleViewDefaultsApplied = authorizationSettings.StockPurchaseCycleViewDefaultsApplied,
                ProjectApplicationPresalesDefaultsApplied = authorizationSettings.ProjectApplicationPresalesDefaultsApplied,
                ProjectApplicationPresalesMaintenanceDefaultsApplied = authorizationSettings.ProjectApplicationPresalesMaintenanceDefaultsApplied,
                BudgetAdditionDefaultsApplied = authorizationSettings.BudgetAdditionDefaultsApplied,
                ProjectManagerClaimDefaultsApplied = authorizationSettings.ProjectManagerClaimDefaultsApplied,
                ProductCategoryDefaultsApplied = authorizationSettings.ProductCategoryDefaultsApplied,
                HistoricalBomSyncDefaultsApplied = authorizationSettings.HistoricalBomSyncDefaultsApplied,
                HistoricalBomDetailDefaultsApplied = authorizationSettings.HistoricalBomDetailDefaultsApplied,
                BomMasterApplyDefaultsApplied = authorizationSettings.BomMasterApplyDefaultsApplied,
                PurchaseCostDefaultsApplied = authorizationSettings.PurchaseCostDefaultsApplied,
                BudgetPurchaseCorrectionDefaultsApplied = authorizationSettings.BudgetPurchaseCorrectionDefaultsApplied,
                ProcurementReturnDefaultsApplied = authorizationSettings.ProcurementReturnDefaultsApplied,
                BomPurchaseReleaseDefaultsApplied = authorizationSettings.BomPurchaseReleaseDefaultsApplied,
                BomEntryOptionsDefaultsApplied = authorizationSettings.BomEntryOptionsDefaultsApplied,
                ProductionFlowControlDefaultsApplied = authorizationSettings.ProductionFlowControlDefaultsApplied,
                ProductionPackageControlDefaultsApplied = authorizationSettings.ProductionPackageControlDefaultsApplied,
                ProductionStatusViewDefaultsApplied = authorizationSettings.ProductionStatusViewDefaultsApplied,
                SupplyFollowDefaultsApplied = authorizationSettings.SupplyFollowDefaultsApplied,
                SelfBoardDefaultsApplied = authorizationSettings.SelfBoardDefaultsApplied,
                SupplyDetailDefaultsApplied = authorizationSettings.SupplyDetailDefaultsApplied,
                ProductionCenterViewDefaultsApplied = authorizationSettings.ProductionCenterViewDefaultsApplied,
                WorkshopDefaultsApplied = authorizationSettings.WorkshopDefaultsApplied,
                ElectricalReleaseDefaultsApplied = authorizationSettings.ElectricalReleaseDefaultsApplied,
                ElectricalDrawingReleaseDefaultsApplied = authorizationSettings.ElectricalDrawingReleaseDefaultsApplied,
                ElectricalApprovalDefaultsApplied = authorizationSettings.ElectricalApprovalDefaultsApplied,
                SparePartPriceViewDefaultsApplied = authorizationSettings.SparePartPriceViewDefaultsApplied,
                ProjectApplicationBudgetDefaultsApplied = authorizationSettings.ProjectApplicationBudgetDefaultsApplied,
                ProjectReportingDefaultsApplied = authorizationSettings.ProjectReportingDefaultsApplied,
                GrrPermissionRetired = authorizationSettings.GrrPermissionRetired,
                ProjectRiskPermissionsRetired = authorizationSettings.ProjectRiskPermissionsRetired,
                ProductionLabelPermissionsUnified = authorizationSettings.ProductionLabelPermissionsUnified
            };
            if (updateRoles) SyncAuthorizationRoles(authorizationSettings, next);
            authorizationSettings = next;
            return Task.FromResult(authorizationSettings);
        }
    }

    private void SyncAuthorizationRoles(AuthorizationSettings previous, AuthorizationSettings next)
    {
        var codes = next.Templates.Select(t => t.RoleCode).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = previous.Templates.Select(t => t.RoleCode).OfType<string>()
            .Where(code => !codes.Contains(code) && roleDefinitions.ContainsKey(code)).ToArray();
        foreach (var code in removed)
            AuthorizationPolicy.CheckRoleDeletion(previous, next, code, roleDefinitions[code].IsSystem, users.Values.Any(u => u.HasRole(code)));
        foreach (var code in removed)
        {
            roleDefinitions.TryRemove(code, out _);
            rolePermissions.TryRemove(code, out _);
        }
        foreach (var code in codes) roleDefinitions.TryAdd(code, new(code, code, string.Empty, UserRole.ProductionViewer));
    }
}
