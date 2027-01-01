using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    private async Task<AuthorizationSettings?> ReadAuthorizationSettingsAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await ReadAuthorizationSettingsAsync(connection, ct);
    }

    private async Task<AuthorizationSettings?> ReadAuthorizationSettingsAsync(MySqlConnection connection, CancellationToken ct, MySqlTransaction? transaction = null)
    {
        var json = await connection.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT setting_value FROM pdm_system_setting WHERE setting_key='authorization_center_v1'", transaction: transaction, cancellationToken: ct));
        return json is null ? null : JsonSerializer.Deserialize<AuthorizationSettings>(json, jsonOptions)
            ?? throw new PdmRuleException("权限配置读取失败，请联系管理员恢复权限配置备份。");
    }

    public async Task<AuthorizationSettings> GetAuthorizationSettingsAsync(CancellationToken ct)
    {
        if (TenantContext.Current?.Authorization is { } snapshot) return snapshot;
        while (true)
        {
            var stored = await ReadAuthorizationSettingsAsync(ct);
            if (stored is null)
            {
                var directory = await GetRolePermissionDirectoryAsync(ct);
                var migrated = AuthorizationMigration.EnableDingTalkSelfBindingDefaults(AuthorizationMigration.PreserveLegacyPlatformUser(
                    AuthorizationMigration.Create(directory, await GetProjectPermissionSettingsAsync(ct)), await ListUsersAsync(ct)));
                await using var connection = await OpenAsync(ct);
                await connection.ExecuteAsync(new CommandDefinition(
                    "INSERT IGNORE INTO pdm_system_setting(setting_key,setting_value,updated_at) VALUES('authorization_center_v1',@Value,UTC_TIMESTAMP(6))",
                    new { Value = JsonSerializer.Serialize(migrated, jsonOptions) }, cancellationToken: ct));
                continue;
            }
            if (stored.RolesUnified && stored.DingTalkSelfBindingDefaultsApplied && stored.AiWebDefaultsApplied
                && stored.UserManagementDefaultsApplied && stored.DocumentReleaseDefaultsApplied
                && stored.MaterialValidationDefaultsApplied && stored.HistoricalProjectImportDefaultsApplied
                && stored.HistoricalProjectImportPlanningDefaultsApplied
                && stored.OriginalBudgetViewDefaultsApplied && stored.BudgetSummaryAmountEditDefaultsApplied && stored.ProjectBudgetExecutionEditDefaultsApplied
                && stored.GalleryViewDefaultsApplied && stored.GalleryPinDefaultsApplied && stored.GalleryAssistantDefaultsApplied
                && stored.OrganizationDeleteDefaultsApplied && stored.DesignToolsUnifiedApplied && stored.ValidationPlanExportDefaultsApplied
                && stored.ProjectDingTalkBindingDefaultsApplied && stored.ProjectDingTalkBindingAdministratorDefaultsApplied
            && stored.BomEntryOptionsDefaultsApplied
            && stored.ProductionFlowControlDefaultsApplied
            && stored.ProductionPackageControlDefaultsApplied
            && stored.ProductionStatusViewDefaultsApplied
            && stored.SupplyFollowDefaultsApplied
            && stored.SelfBoardDefaultsApplied
            && stored.SupplyDetailDefaultsApplied
            && stored.ProductionCenterViewDefaultsApplied
            && stored.WorkshopDefaultsApplied
            && stored.ElectricalReleaseDefaultsApplied && stored.ElectricalDrawingReleaseDefaultsApplied
            && stored.ElectricalDrawingUploadDefaultsApplied
            && stored.ElectricalApprovalDefaultsApplied
            && stored.SparePartPriceViewDefaultsApplied
            && stored.ProjectApplicationBudgetDefaultsApplied
            && stored.ProjectReportingDefaultsApplied
            && stored.GrrPermissionRetired
            && stored.ProjectRiskPermissionsRetired
            && stored.ProductionLabelPermissionsUnified
            && stored.ProcessInspectionDefaultsApplied
            && stored.ApprovalNodePermissionsApplied
            && stored.IndependentStaffingApplied
                && stored.WorkHoursSettingsDefaultsApplied && stored.ProjectMemberTodoDefaultsApplied && stored.StockPurchaseCycleViewDefaultsApplied
                && stored.NotificationReminderDefaultsApplied && stored.BudgetPurchaseCorrectionDefaultsApplied && stored.BomPurchaseReleaseDefaultsApplied
                && stored.ProcurementReturnDefaultsApplied
                && stored.ProjectApplicationPresalesDefaultsApplied && stored.PurchaseCostDefaultsApplied && stored.HistoricalBomSyncDefaultsApplied && stored.HistoricalBomDetailDefaultsApplied
                && stored.ProjectApplicationPresalesMaintenanceDefaultsApplied
                && stored.BudgetAdditionDefaultsApplied
                && stored.ProjectManagerClaimDefaultsApplied
                && stored.ProductCategoryDefaultsApplied
                && stored.BomMasterApplyDefaultsApplied) return stored;
            var defaults = AuthorizationMigration.EnableAiWebDefaults(AuthorizationMigration.EnableDingTalkSelfBindingDefaults(stored));
            var upgraded = AuthorizationMigration.EnableHistoricalProjectImportDefaults(
                AuthorizationMigration.EnableMaterialValidationDefaults(AuthorizationMigration.EnableDocumentReleaseDefaults(AuthorizationMigration.EnableUserManagementDefaults(defaults))));
            upgraded = AuthorizationMigration.EnableOriginalBudgetViewDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableBudgetSummaryAmountEditDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProjectBudgetExecutionEditDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableGalleryViewDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableGalleryPinDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableGalleryAssistantDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableOrganizationDeleteDefaults(upgraded);
            upgraded = AuthorizationMigration.UnifyDesignTools(upgraded);
            upgraded = AuthorizationMigration.EnableProcessInspectionDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableApprovalNodePermissions(upgraded);
            upgraded = AuthorizationMigration.EnableIndependentStaffingDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableValidationPlanExportDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProjectDingTalkBindingDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProjectDingTalkBindingAdministratorDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableWorkHoursSettingsDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableNotificationReminderDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProjectMemberTodoDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableStockPurchaseCycleViewDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProjectApplicationPresalesDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProjectApplicationPresalesMaintenanceDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableBudgetAdditionDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProjectManagerClaimDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProductCategoryDefaults(upgraded);
            upgraded = AuthorizationMigration.EnablePurchaseCostDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableHistoricalBomSyncDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableHistoricalBomDetailDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableBomMasterApplyDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableBudgetPurchaseCorrectionDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProcurementReturnDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableBomPurchaseReleaseDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableBomEntryOptionsDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProductionFlowControlDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProductionPackageControlDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProductionStatusViewDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableSupplyFollowDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableSelfBoardDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableSupplyDetailDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProductionCenterViewDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableWorkshopDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableElectricalReleaseDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableElectricalDrawingReleaseDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableElectricalDrawingUploadDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableElectricalApprovalDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableSparePartPriceViewDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProjectApplicationBudgetDefaults(upgraded);
            upgraded = AuthorizationMigration.EnableProjectReportingDefaults(upgraded);
            upgraded = AuthorizationMigration.RetireGrrPermission(upgraded);
            upgraded = AuthorizationMigration.RetireProjectRiskPermissions(upgraded);
            upgraded = AuthorizationMigration.UnifyProductionLabelPermissions(upgraded);
        var addedRoles = upgraded.Templates.Select(role => role.RoleCode).OfType<string>()
            .Except(stored.Templates.Select(role => role.RoleCode).OfType<string>(), StringComparer.OrdinalIgnoreCase).Any();
            try { return await CommitAuthorizationSettingsAsync(upgraded, stored.Revision, !stored.RolesUnified || addedRoles, ct); }
            catch (PdmConflictException)
            {
                // Retry with the latest revision if another request changed the configuration.
            }
        }
    }

    public async Task<AuthorizationSettings> SaveAuthorizationSettingsAsync(AuthorizationSettings settings, long expectedRevision, CancellationToken ct, bool updateRoles = false)
    {
        await GetAuthorizationSettingsAsync(ct);
        return await CommitAuthorizationSettingsAsync(settings, expectedRevision, updateRoles, ct);
    }

    private async Task<AuthorizationSettings> CommitAuthorizationSettingsAsync(AuthorizationSettings settings, long expectedRevision, bool updateRoles, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var json = await connection.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT setting_value FROM pdm_system_setting WHERE setting_key='authorization_center_v1' FOR UPDATE", transaction: transaction, cancellationToken: ct));
        var previous = JsonSerializer.Deserialize<AuthorizationSettings>(json!, jsonOptions)!;
        if (previous.Revision != expectedRevision) throw new PdmConflictException("权限配置已被其他人修改，请刷新后重新核对。");
        await LockOrganizationReferencesAsync(connection, transaction,
            OrganizationUnitDeletion.AuthorizationUnits(settings).Except(OrganizationUnitDeletion.AuthorizationUnits(previous)), ct);
        var existingSubjects = previous.Assignments.Select(assignment => assignment.Username).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newSubjects = settings.Assignments.Select(assignment => assignment.Username)
            .Where(username => !existingSubjects.Contains(username)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // 删除账号也先锁定此配置。授权保存时再次核对新引用，避免提交已被删除的人员。
        if (newSubjects.Length > 0 && await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM pdm_user WHERE username IN @Usernames", new { Usernames = newSubjects },
                transaction, cancellationToken: ct)) != newSubjects.Length)
            throw new PdmConflictException("授权人员已发生变化，请刷新人员列表后重新选择。");
        var saved = (updateRoles ? AuthorizationPolicy.BindRoles(settings) : settings) with
        {
            Revision = expectedRevision + 1,
            RolesUnified = previous.RolesUnified || updateRoles,
            DingTalkSelfBindingDefaultsApplied = previous.DingTalkSelfBindingDefaultsApplied || settings.DingTalkSelfBindingDefaultsApplied,
            AiWebDefaultsApplied = previous.AiWebDefaultsApplied || settings.AiWebDefaultsApplied,
            UserManagementDefaultsApplied = previous.UserManagementDefaultsApplied || settings.UserManagementDefaultsApplied,
            DocumentReleaseDefaultsApplied = previous.DocumentReleaseDefaultsApplied || settings.DocumentReleaseDefaultsApplied,
            MaterialValidationDefaultsApplied = previous.MaterialValidationDefaultsApplied || settings.MaterialValidationDefaultsApplied,
            HistoricalProjectImportDefaultsApplied = previous.HistoricalProjectImportDefaultsApplied || settings.HistoricalProjectImportDefaultsApplied,
            HistoricalProjectImportPlanningDefaultsApplied = previous.HistoricalProjectImportPlanningDefaultsApplied || settings.HistoricalProjectImportPlanningDefaultsApplied,
            OriginalBudgetViewDefaultsApplied = previous.OriginalBudgetViewDefaultsApplied || settings.OriginalBudgetViewDefaultsApplied,
            BudgetSummaryAmountEditDefaultsApplied = previous.BudgetSummaryAmountEditDefaultsApplied || settings.BudgetSummaryAmountEditDefaultsApplied,
            ProjectBudgetExecutionEditDefaultsApplied = previous.ProjectBudgetExecutionEditDefaultsApplied || settings.ProjectBudgetExecutionEditDefaultsApplied,
            GalleryViewDefaultsApplied = previous.GalleryViewDefaultsApplied || settings.GalleryViewDefaultsApplied,
            GalleryPinDefaultsApplied = previous.GalleryPinDefaultsApplied || settings.GalleryPinDefaultsApplied,
            GalleryAssistantDefaultsApplied = previous.GalleryAssistantDefaultsApplied || settings.GalleryAssistantDefaultsApplied,
            OrganizationDeleteDefaultsApplied = previous.OrganizationDeleteDefaultsApplied || settings.OrganizationDeleteDefaultsApplied,
            GageDefaultsApplied = previous.GageDefaultsApplied || settings.GageDefaultsApplied,
            DesignToolsUnifiedApplied = previous.DesignToolsUnifiedApplied || settings.DesignToolsUnifiedApplied,
            ProcessInspectionDefaultsApplied = previous.ProcessInspectionDefaultsApplied || settings.ProcessInspectionDefaultsApplied,
            ApprovalNodePermissionsApplied = previous.ApprovalNodePermissionsApplied || settings.ApprovalNodePermissionsApplied,
            IndependentStaffingApplied = previous.IndependentStaffingApplied || settings.IndependentStaffingApplied,
            ValidationPlanExportDefaultsApplied = previous.ValidationPlanExportDefaultsApplied || settings.ValidationPlanExportDefaultsApplied,
            ProjectDingTalkBindingDefaultsApplied = previous.ProjectDingTalkBindingDefaultsApplied || settings.ProjectDingTalkBindingDefaultsApplied,
            ProjectDingTalkBindingAdministratorDefaultsApplied = previous.ProjectDingTalkBindingAdministratorDefaultsApplied || settings.ProjectDingTalkBindingAdministratorDefaultsApplied,
            WorkHoursSettingsDefaultsApplied = previous.WorkHoursSettingsDefaultsApplied || settings.WorkHoursSettingsDefaultsApplied,
            NotificationReminderDefaultsApplied = previous.NotificationReminderDefaultsApplied || settings.NotificationReminderDefaultsApplied,
            ProjectMemberTodoDefaultsApplied = previous.ProjectMemberTodoDefaultsApplied || settings.ProjectMemberTodoDefaultsApplied,
            StockPurchaseCycleViewDefaultsApplied = previous.StockPurchaseCycleViewDefaultsApplied || settings.StockPurchaseCycleViewDefaultsApplied,
            ProjectApplicationPresalesDefaultsApplied = previous.ProjectApplicationPresalesDefaultsApplied || settings.ProjectApplicationPresalesDefaultsApplied,
            ProjectApplicationPresalesMaintenanceDefaultsApplied = previous.ProjectApplicationPresalesMaintenanceDefaultsApplied || settings.ProjectApplicationPresalesMaintenanceDefaultsApplied,
            BudgetAdditionDefaultsApplied = previous.BudgetAdditionDefaultsApplied || settings.BudgetAdditionDefaultsApplied,
            ProjectManagerClaimDefaultsApplied = previous.ProjectManagerClaimDefaultsApplied || settings.ProjectManagerClaimDefaultsApplied,
            ProductCategoryDefaultsApplied = previous.ProductCategoryDefaultsApplied || settings.ProductCategoryDefaultsApplied,
            HistoricalBomSyncDefaultsApplied = previous.HistoricalBomSyncDefaultsApplied || settings.HistoricalBomSyncDefaultsApplied,
            HistoricalBomDetailDefaultsApplied = previous.HistoricalBomDetailDefaultsApplied || settings.HistoricalBomDetailDefaultsApplied,
            BomMasterApplyDefaultsApplied = previous.BomMasterApplyDefaultsApplied || settings.BomMasterApplyDefaultsApplied,
            PurchaseCostDefaultsApplied = previous.PurchaseCostDefaultsApplied || settings.PurchaseCostDefaultsApplied,
            BudgetPurchaseCorrectionDefaultsApplied = previous.BudgetPurchaseCorrectionDefaultsApplied || settings.BudgetPurchaseCorrectionDefaultsApplied,
            ProcurementReturnDefaultsApplied = previous.ProcurementReturnDefaultsApplied || settings.ProcurementReturnDefaultsApplied,
            BomPurchaseReleaseDefaultsApplied = previous.BomPurchaseReleaseDefaultsApplied || settings.BomPurchaseReleaseDefaultsApplied,
            BomEntryOptionsDefaultsApplied = previous.BomEntryOptionsDefaultsApplied || settings.BomEntryOptionsDefaultsApplied,
            ProductionFlowControlDefaultsApplied = previous.ProductionFlowControlDefaultsApplied || settings.ProductionFlowControlDefaultsApplied,
            ProductionPackageControlDefaultsApplied = previous.ProductionPackageControlDefaultsApplied || settings.ProductionPackageControlDefaultsApplied,
            ProductionStatusViewDefaultsApplied = previous.ProductionStatusViewDefaultsApplied || settings.ProductionStatusViewDefaultsApplied,
            SupplyFollowDefaultsApplied = previous.SupplyFollowDefaultsApplied || settings.SupplyFollowDefaultsApplied,
            SelfBoardDefaultsApplied = previous.SelfBoardDefaultsApplied || settings.SelfBoardDefaultsApplied,
            SupplyDetailDefaultsApplied = previous.SupplyDetailDefaultsApplied || settings.SupplyDetailDefaultsApplied,
            ProductionCenterViewDefaultsApplied = previous.ProductionCenterViewDefaultsApplied || settings.ProductionCenterViewDefaultsApplied,
            WorkshopDefaultsApplied = previous.WorkshopDefaultsApplied || settings.WorkshopDefaultsApplied,
            ElectricalReleaseDefaultsApplied = previous.ElectricalReleaseDefaultsApplied || settings.ElectricalReleaseDefaultsApplied,
            ElectricalDrawingReleaseDefaultsApplied = previous.ElectricalDrawingReleaseDefaultsApplied || settings.ElectricalDrawingReleaseDefaultsApplied,
            ElectricalApprovalDefaultsApplied = previous.ElectricalApprovalDefaultsApplied || settings.ElectricalApprovalDefaultsApplied,
            SparePartPriceViewDefaultsApplied = previous.SparePartPriceViewDefaultsApplied || settings.SparePartPriceViewDefaultsApplied,
            ProjectApplicationBudgetDefaultsApplied = previous.ProjectApplicationBudgetDefaultsApplied || settings.ProjectApplicationBudgetDefaultsApplied,
            ProjectReportingDefaultsApplied = previous.ProjectReportingDefaultsApplied || settings.ProjectReportingDefaultsApplied,
            GrrPermissionRetired = previous.GrrPermissionRetired || settings.GrrPermissionRetired,
            ProjectRiskPermissionsRetired = previous.ProjectRiskPermissionsRetired || settings.ProjectRiskPermissionsRetired,
            ProductionLabelPermissionsUnified = previous.ProductionLabelPermissionsUnified || settings.ProductionLabelPermissionsUnified
        };
        if (updateRoles) await SyncAuthorizationRolesAsync(connection, transaction, previous, saved, ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT IGNORE INTO pdm_system_setting(setting_key,setting_value,updated_at) VALUES(@Backup,@Previous,UTC_TIMESTAMP(6))",
            new { Backup = $"authorization_center_backup_{expectedRevision}", Previous = json }, transaction, cancellationToken: ct));
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE pdm_system_setting SET setting_value=@Value,updated_at=UTC_TIMESTAMP(6) WHERE setting_key='authorization_center_v1'",
            new { Value = JsonSerializer.Serialize(saved, jsonOptions) }, transaction, cancellationToken: ct));
        await transaction.CommitAsync(ct);
        if (TenantContext.Current is { } tenant) TenantContext.Set(tenant with { Authorization = saved });
        return saved;
    }

    private static async Task SyncAuthorizationRolesAsync(MySqlConnection connection, MySqlTransaction transaction, AuthorizationSettings previous, AuthorizationSettings next, CancellationToken ct)
    {
        var definitions = (await connection.QueryAsync<RoleDefinitionDataRow>(new CommandDefinition(
            "SELECT role_code RoleCode, is_system IsSystem FROM role_definition FOR UPDATE", transaction: transaction, cancellationToken: ct)))
            .ToDictionary(role => role.RoleCode, StringComparer.OrdinalIgnoreCase);
        var activeCodes = next.Templates.Select(role => role.RoleCode).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var code in previous.Templates.Select(role => role.RoleCode).OfType<string>().Where(code => !activeCodes.Contains(code)))
        {
            if (!definitions.TryGetValue(code, out var role)) continue;
            var parameters = new { RoleCode = code };
            var hasMembers = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT EXISTS(SELECT 1 FROM pdm_user_role WHERE role_code=@RoleCode)
                    OR EXISTS(SELECT 1 FROM pdm_user WHERE assigned_role_code=@RoleCode)
                """, parameters, transaction, cancellationToken: ct)) != 0;
            AuthorizationPolicy.CheckRoleDeletion(previous, next, code, role.IsSystem, hasMembers);
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM role_permission WHERE role_code=@RoleCode", parameters, transaction, cancellationToken: ct));
            try
            {
                await connection.ExecuteAsync(new CommandDefinition("DELETE FROM role_definition WHERE role_code=@RoleCode", parameters, transaction, cancellationToken: ct));
            }
            catch (MySqlException error) when (error.Number == 1451)
            {
                throw new PdmConflictException("该角色仍被使用，请先撤销相关分配。");
            }
        }
        foreach (var code in activeCodes.Where(code => !definitions.ContainsKey(code)))
        {
            // The row supplies the stable key for account membership. Names and grants come from the role in the center.
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO role_definition(role_code,role_name,description,base_role,is_system,created_at,updated_at)
                VALUES(@RoleCode,@RoleCode,'',@BaseRole,0,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
                """, new { RoleCode = code, BaseRole = nameof(UserRole.ProductionViewer) }, transaction, cancellationToken: ct));
        }
    }
}
