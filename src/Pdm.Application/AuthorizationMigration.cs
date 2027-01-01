using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

/// <summary>仅首次迁移使用旧角色规则，运行时不调用此处决定权限。</summary>
public static class AuthorizationMigration
{
    public static AuthorizationSettings UnifyProductionLabelPermissions(AuthorizationSettings settings)
    {
        if (settings.ProductionLabelPermissionsUnified) return settings;
        var templates = settings.Templates.Select(role =>
        {
            var scopes = role.Grants.Where(grant => grant.Permission == ProductionMobilePermissions.ManageLabels
                    || ProductionMobilePermissions.LegacyLabelCodes.Contains(grant.Permission))
                .SelectMany(grant => grant.Scopes).Distinct(StringComparer.Ordinal).ToArray();
            if (role.RoleCode == nameof(UserRole.Administrator) || scopes.Contains("company"))
                scopes = ["company"];
            var grants = role.Grants.Where(grant => grant.Permission != ProductionMobilePermissions.ManageLabels
                && !ProductionMobilePermissions.LegacyLabelCodes.Contains(grant.Permission));
            return role with { Grants = scopes.Length == 0 ? grants.ToArray() : [.. grants, new(ProductionMobilePermissions.ManageLabels, scopes)] };
        }).ToArray();
        return settings with
        {
            ProductionLabelPermissionsUnified = true,
            Templates = templates
        };
    }

    public static AuthorizationSettings RetireProjectRiskPermissions(AuthorizationSettings settings) =>
        settings.ProjectRiskPermissionsRetired ? settings : settings with
        {
            ProjectRiskPermissionsRetired = true,
            Templates = settings.Templates.Select(role => role with
            {
                Grants = role.Grants.Where(grant => grant.Permission is not ("project.risk.manage" or "project.risk.close-others")).ToArray()
            }).ToArray()
        };

    public static AuthorizationSettings RetireGrrPermission(AuthorizationSettings settings) =>
        settings.GrrPermissionRetired ? settings : settings with
        {
            GrrPermissionRetired = true,
            Templates = settings.Templates.Select(role => role with
            {
                Grants = role.Grants.Where(grant => grant.Permission != "design-tools.grr.use").ToArray()
            }).ToArray()
        };

    public static AuthorizationSettings EnableNotificationReminderDefaults(AuthorizationSettings settings) =>
        settings.NotificationReminderDefaultsApplied ? settings : settings with
        {
            NotificationReminderDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.NotificationRemindersManage)
        };

    public static AuthorizationSettings EnableWorkHoursSettingsDefaults(AuthorizationSettings settings) =>
        settings.WorkHoursSettingsDefaultsApplied ? settings : settings with
        {
            WorkHoursSettingsDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.WorkHoursSettingsManage)
        };

    public static AuthorizationSettings EnableProjectMemberTodoDefaults(AuthorizationSettings settings) =>
        settings.ProjectMemberTodoDefaultsApplied ? settings : settings with
        {
            ProjectMemberTodoDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, FunctionPermissionCatalog.ProjectMemberTodoView)
        };

    public static AuthorizationSettings EnableStockPurchaseCycleViewDefaults(AuthorizationSettings settings) =>
        settings.StockPurchaseCycleViewDefaultsApplied ? settings : settings with
        {
            StockPurchaseCycleViewDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.StockPurchaseCycleView)
        };

    public static AuthorizationSettings EnableProjectApplicationPresalesDefaults(AuthorizationSettings settings) =>
        settings.ProjectApplicationPresalesDefaultsApplied ? settings : settings with
        {
            ProjectApplicationPresalesDefaultsApplied = true,
            Templates = settings.Templates.Select(role => role.RoleCode is "Administrator" or "PresalesEngineer" or "SalesManager"
                ? AddCompanyDefaults(role, PermissionCodes.ProjectApplicationPresalesConfirm)
                : role).ToArray()
        };

    public static AuthorizationSettings EnableBudgetAdditionDefaults(AuthorizationSettings settings) =>
        settings.BudgetAdditionDefaultsApplied ? settings : settings with
        {
            BudgetAdditionDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ProjectApplicationBudgetAdd,
                PermissionCodes.ProjectBudgetAdjustmentReceive)
        };

    public static AuthorizationSettings EnableProjectApplicationPresalesMaintenanceDefaults(AuthorizationSettings settings) =>
        settings.ProjectApplicationPresalesMaintenanceDefaultsApplied ? settings : settings with
        {
            ProjectApplicationPresalesMaintenanceDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ProjectApplicationPresalesMaintain)
        };

    public static AuthorizationSettings EnableProjectManagerClaimDefaults(AuthorizationSettings settings) =>
        settings.ProjectManagerClaimDefaultsApplied ? settings : settings with
        {
            ProjectManagerClaimDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ProjectManagerClaim)
        };

    public static AuthorizationSettings EnableProductCategoryDefaults(AuthorizationSettings settings) =>
        settings.ProductCategoryDefaultsApplied ? settings : settings with
        {
            ProductCategoryDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ProductCategoryManage)
        };

    public static AuthorizationSettings EnableBomMasterApplyDefaults(AuthorizationSettings settings) =>
        settings.BomMasterApplyDefaultsApplied ? settings : settings with
        {
            BomMasterApplyDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.BomMasterApply)
        };

    public static AuthorizationSettings EnableHistoricalBomSyncDefaults(AuthorizationSettings settings) =>
        settings.HistoricalBomSyncDefaultsApplied ? settings : settings with
        {
            HistoricalBomSyncDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.HistoricalBomSync)
        };

    public static AuthorizationSettings EnableHistoricalBomDetailDefaults(AuthorizationSettings settings) =>
        settings.HistoricalBomDetailDefaultsApplied ? settings : settings with
        {
            HistoricalBomDetailDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.HistoricalBomDetail)
        };

    public static AuthorizationSettings EnablePurchaseCostDefaults(AuthorizationSettings settings) =>
        settings.PurchaseCostDefaultsApplied ? settings : settings with
        {
            PurchaseCostDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PurchaseCostPermissions.StandardView, PurchaseCostPermissions.Manage)
        };

    public static AuthorizationSettings EnableBudgetPurchaseCorrectionDefaults(AuthorizationSettings settings) =>
        settings.BudgetPurchaseCorrectionDefaultsApplied ? settings : settings with
        {
            BudgetPurchaseCorrectionDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ProjectBudgetPurchaseCorrectionEdit)
        };

    public static AuthorizationSettings EnableProcurementReturnDefaults(AuthorizationSettings settings) =>
        settings.ProcurementReturnDefaultsApplied ? settings : settings with
        {
            ProcurementReturnDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ProjectProcurementReturnEdit)
        };

    public static AuthorizationSettings EnableBomPurchaseReleaseDefaults(AuthorizationSettings settings) =>
        settings.BomPurchaseReleaseDefaultsApplied ? settings : settings with
        {
            BomPurchaseReleaseDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, "release.outside.create", "release.finalize")
        };

    public static AuthorizationSettings EnableProjectDingTalkBindingDefaults(AuthorizationSettings settings) =>
        settings.ProjectDingTalkBindingDefaultsApplied ? settings : settings with
        {
            ProjectDingTalkBindingDefaultsApplied = true,
            Templates = settings.Templates.Select(role => role.RoleCode == "ProjectManager"
                && role.Grants.All(grant => grant.Permission != AuthorizationActions.ProjectDingTalkBindingManage)
                ? role with { Grants = [.. role.Grants, new(AuthorizationActions.ProjectDingTalkBindingManage, ["root-primary-manager"])] }
                : role).ToArray()
        };

    public static AuthorizationSettings EnableProjectDingTalkBindingAdministratorDefaults(AuthorizationSettings settings) =>
        settings.ProjectDingTalkBindingAdministratorDefaultsApplied ? settings : settings with
        {
            ProjectDingTalkBindingAdministratorDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, AuthorizationActions.ProjectDingTalkBindingManage)
        };

    private const string LegacyProjectApplicationBudgetRoleKey = "project-application-budget-division-manager";
    private static readonly string[] UserManagementPermissions = [PermissionCodes.UserDeactivate, PermissionCodes.UserDelete];
    private static readonly string[] BudgetSummaryAmountEditPermissions =
    [
        PermissionCodes.ProjectMaterialBudgetAmountEdit, PermissionCodes.ProjectMaterialActualAmountEdit,
        PermissionCodes.ProjectLaborBudgetAmountEdit, PermissionCodes.ProjectLaborActualAmountEdit
    ];

    public static AuthorizationSettings EnableBudgetSummaryAmountEditDefaults(AuthorizationSettings settings) =>
        settings.BudgetSummaryAmountEditDefaultsApplied ? settings : settings with
        {
            BudgetSummaryAmountEditDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, BudgetSummaryAmountEditPermissions)
        };

    public static AuthorizationSettings EnableProjectBudgetExecutionEditDefaults(AuthorizationSettings settings) =>
        settings.ProjectBudgetExecutionEditDefaultsApplied ? settings : settings with
        {
            ProjectBudgetExecutionEditDefaultsApplied = true,
            Templates = settings.Templates.Select(role => role.RoleCode is nameof(UserRole.PlanningManager) or nameof(UserRole.Administrator)
                ? AddCompanyDefaults(role, PermissionCodes.ProjectBudgetExecutionEdit)
                : role).ToArray()
        };

    public static AuthorizationSettings EnableGalleryViewDefaults(AuthorizationSettings settings) =>
        settings.GalleryViewDefaultsApplied ? settings : settings with
        {
            GalleryViewDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, ProjectCenterPermissions.GalleryView)
        };

    public static AuthorizationSettings EnableIndependentStaffingDefaults(AuthorizationSettings settings) =>
        settings.IndependentStaffingApplied ? settings : settings with
        {
            IndependentStaffingApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ProjectChildManagerAssign, PermissionCodes.ProjectCustomPositionAssign)
        };

    public static AuthorizationSettings EnableApprovalNodePermissions(AuthorizationSettings settings) =>
        settings.ApprovalNodePermissionsApplied ? settings : settings with
        {
            ApprovalNodePermissionsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.MaterialCodeApprove, PermissionCodes.ReleaseNodeApprove)
        };

    public static AuthorizationSettings EnableProcessInspectionDefaults(AuthorizationSettings settings) =>
        settings.ProcessInspectionDefaultsApplied ? settings : settings with
        {
            ProcessInspectionDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, ProcessInspectionPermissions.Codes)
        };

    public static AuthorizationSettings EnableGalleryPinDefaults(AuthorizationSettings settings) =>
        settings.GalleryPinDefaultsApplied ? settings : settings with
        {
            GalleryPinDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ProjectGalleryPin)
        };

    public static AuthorizationSettings EnableGalleryAssistantDefaults(AuthorizationSettings settings) =>
        settings.GalleryAssistantDefaultsApplied ? settings : settings with
        {
            GalleryAssistantDefaultsApplied = true,
            Templates = settings.Templates.Select(role => role.RoleCode is "SalesAssistant" or "TechnicalAssistant"
                ? AddCompanyDefaults(role, ProjectCenterPermissions.GalleryView, PermissionCodes.ProjectGalleryPin)
                : role).ToArray()
        };

    private static AuthorizationTemplate[] GrantAdministratorDefaults(AuthorizationSettings settings, params string[] permissions) =>
        settings.Templates.Select(role => role.RoleCode == nameof(UserRole.Administrator)
            ? AddCompanyDefaults(role, permissions)
            : role).ToArray();

    private static AuthorizationTemplate AddCompanyDefaults(AuthorizationTemplate role, params string[] permissions) =>
        role with { Grants = [..role.Grants, ..permissions
            .Where(permission => !role.Grants.Any(grant => grant.Permission == permission))
            .Select(permission => new AuthorizationGrant(permission, ["company"]))] };

    public static AuthorizationSettings EnableOrganizationDeleteDefaults(AuthorizationSettings settings) =>
        settings.OrganizationDeleteDefaultsApplied ? settings : settings with
        {
            OrganizationDeleteDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.OrganizationDelete)
        };

    private const string LegacyCycleTimeEntry = "design-tools.cycle-time.use";
    private const string LegacyGageEntry = "design-tools.gage.use";

    public static AuthorizationSettings UnifyDesignTools(AuthorizationSettings settings) =>
        settings.DesignToolsUnifiedApplied ? settings : settings with
        {
            DesignToolsUnifiedApplied = true,
            Templates = settings.Templates.Select(UnifyDesignToolsGrants).ToArray()
        };

    private static AuthorizationTemplate UnifyDesignToolsGrants(AuthorizationTemplate role)
    {
        var grants = role.Grants.Where(grant => !grant.Permission.StartsWith("design-tools.cycle-time.", StringComparison.Ordinal)
            && !grant.Permission.StartsWith("design-tools.gage.", StringComparison.Ordinal)).ToArray();
        if (grants.Any(grant => grant.Permission == DesignToolsPermissions.Use)) return role with { Grants = grants };

        var scopes = role.Grants.Where(grant => grant.Permission is LegacyCycleTimeEntry or LegacyGageEntry)
            .SelectMany(grant => grant.Scopes)
            .Where(scope => scope == "company" || AuthorizationActions.TryGetCompanyScope(scope, out _))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (scopes.Length > 0)
            return role with { Grants = [.. grants, new(DesignToolsPermissions.Use, scopes.Contains("company") ? ["company"] : scopes)] };
        if (role.RoleCode == nameof(UserRole.Administrator))
            return AddCompanyDefaults(role with { Grants = grants }, DesignToolsPermissions.Use);
        return grants.Length == role.Grants.Count ? role : role with { Grants = grants };
    }

    public static AuthorizationSettings EnableValidationPlanExportDefaults(AuthorizationSettings settings) =>
        settings.ValidationPlanExportDefaultsApplied ? settings : settings with
        {
            ValidationPlanExportDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ValidationPlanExport)
        };

    public static AuthorizationSettings EnableOriginalBudgetViewDefaults(AuthorizationSettings settings) =>
        settings.OriginalBudgetViewDefaultsApplied ? settings : settings with
        {
            OriginalBudgetViewDefaultsApplied = true,
            Templates = settings.Templates.Select(role => role.RoleCode == nameof(UserRole.PlanningManager)
                && !role.Grants.Any(grant => grant.Permission == PermissionCodes.ProjectOriginalBudgetView)
                ? role with { Grants = [..role.Grants, new(PermissionCodes.ProjectOriginalBudgetView, ["company"])] }
                : role).ToArray()
        };

    public static AuthorizationSettings EnableMaterialValidationDefaults(AuthorizationSettings settings) =>
        settings.MaterialValidationDefaultsApplied ? settings : settings with
        {
            MaterialValidationDefaultsApplied = true,
            Templates = settings.Templates.Select(role => role.RoleCode == nameof(UserRole.Administrator)
                && !role.Grants.Any(grant => grant.Permission == PermissionCodes.MaterialValidationManage)
                ? role with { Grants = [..role.Grants, new(PermissionCodes.MaterialValidationManage, ["company"])] }
                : role).ToArray()
        };

    public static AuthorizationSettings EnableHistoricalProjectImportDefaults(AuthorizationSettings settings)
    {
        if (settings.HistoricalProjectImportDefaultsApplied && settings.HistoricalProjectImportPlanningDefaultsApplied) return settings;
        return settings with
        {
            HistoricalProjectImportDefaultsApplied = true,
            HistoricalProjectImportPlanningDefaultsApplied = true,
            Templates = settings.Templates.Select(role => role.RoleCode switch
            {
                nameof(UserRole.Administrator) when !settings.HistoricalProjectImportDefaultsApplied =>
                    AddCompanyDefaults(role, PermissionCodes.ProjectHistoricalImport),
                nameof(UserRole.PlanningManager) when !settings.HistoricalProjectImportPlanningDefaultsApplied =>
                    AddCompanyDefaults(role, PermissionCodes.ProjectHistoricalImport),
                _ => role
            }).ToArray()
        };
    }

    public static AuthorizationSettings EnableBomEntryOptionsDefaults(AuthorizationSettings settings) =>
        settings.BomEntryOptionsDefaultsApplied ? settings : settings with
        {
            BomEntryOptionsDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.BomEntryOptionsManage)
        };

    public static AuthorizationSettings EnableProductionFlowControlDefaults(AuthorizationSettings settings) =>
        settings.ProductionFlowControlDefaultsApplied ? settings : settings with
        {
            ProductionFlowControlDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ProductionFlowControl)
        };

    public static AuthorizationSettings EnableProductionPackageControlDefaults(AuthorizationSettings settings) =>
        settings.ProductionPackageControlDefaultsApplied ? settings : settings with
        {
            ProductionPackageControlDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ProductionTrackingManage,
                PermissionCodes.ProductionPackageCancel, PermissionCodes.ProductionTrackingSettings)
        };

    public static AuthorizationSettings EnableProductionStatusViewDefaults(AuthorizationSettings settings) =>
        settings.ProductionStatusViewDefaultsApplied ? settings : settings with
        {
            ProductionStatusViewDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ProductionStatusView)
        };

    public static AuthorizationSettings EnableSparePartPriceViewDefaults(AuthorizationSettings settings) =>
        settings.SparePartPriceViewDefaultsApplied ? settings : settings with
        {
            SparePartPriceViewDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, SparePartPermissions.PriceView)
        };

    public static AuthorizationSettings EnableElectricalApprovalDefaults(AuthorizationSettings settings) =>
        settings.ElectricalApprovalDefaultsApplied ? settings : settings with
        {
            ElectricalApprovalDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, ElectricalApprovalPermissions.Codes)
        };

    public static AuthorizationSettings EnableElectricalDrawingUploadDefaults(AuthorizationSettings settings) =>
        settings.ElectricalDrawingUploadDefaultsApplied ? settings : settings with
        {
            ElectricalDrawingUploadDefaultsApplied = true,
            Templates = settings.Templates.Select(role => role.RoleCode is "HardwareEngineer" or nameof(UserRole.Administrator)
                ? AddCompanyDefaults(role, PermissionCodes.ElectricalDrawingUpload)
                : role).ToArray()
        };

    public static AuthorizationSettings EnableElectricalReleaseDefaults(AuthorizationSettings settings) =>
        settings.ElectricalReleaseDefaultsApplied ? settings : settings with
        {
            ElectricalReleaseDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, ElectricalReleasePermissions.Codes)
        };

    public static AuthorizationSettings EnableElectricalDrawingReleaseDefaults(AuthorizationSettings settings) =>
        settings.ElectricalDrawingReleaseDefaultsApplied ? settings : settings with
        {
            ElectricalDrawingReleaseDefaultsApplied = true,
            Templates = settings.Templates.Select(role => role.RoleCode switch
            {
                nameof(UserRole.Administrator) => AddCompanyDefaults(role, ElectricalDrawingReleasePermissions.View,
                    ElectricalDrawingReleasePermissions.Submit, ElectricalDrawingReleasePermissions.Final),
                "HardwareEngineer" => AddCompanyDefaults(role, ElectricalDrawingReleasePermissions.View, ElectricalDrawingReleasePermissions.Submit),
                nameof(UserRole.Approver) => AddCompanyDefaults(role, ElectricalDrawingReleasePermissions.Final),
                _ => role
            }).ToArray()
        };

    public static AuthorizationSettings EnableWorkshopDefaults(AuthorizationSettings settings) =>
        settings.WorkshopDefaultsApplied ? settings : settings with
        {
            WorkshopDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, WorkshopPermissions.Codes)
        };

    public static AuthorizationSettings EnableSupplyFollowDefaults(AuthorizationSettings settings) =>
        settings.SupplyFollowDefaultsApplied ? settings : settings with
        {
            SupplyFollowDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, ProductionCenterPermissions.SupplyView, ProductionCenterPermissions.SupplyFollow)
        };

    public static AuthorizationSettings EnableSelfBoardDefaults(AuthorizationSettings settings) =>
        settings.SelfBoardDefaultsApplied ? settings : settings with
        {
            SelfBoardDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, ProductionCenterPermissions.SelfBoardView)
        };

    public static AuthorizationSettings EnableSupplyDetailDefaults(AuthorizationSettings settings) =>
        settings.SupplyDetailDefaultsApplied ? settings : settings with
        {
            SupplyDetailDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, ProductionCenterPermissions.SupplyDetailCodes)
        };

    public static AuthorizationSettings EnableProductionCenterViewDefaults(AuthorizationSettings settings) =>
        settings.ProductionCenterViewDefaultsApplied ? settings : settings with
        {
            ProductionCenterViewDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, ProductionCenterPermissions.NewCodes)
        };

    public static AuthorizationSettings EnableProjectApplicationBudgetDefaults(AuthorizationSettings settings) =>
        settings.ProjectApplicationBudgetDefaultsApplied ? settings : settings with
        {
            ProjectApplicationBudgetDefaultsApplied = true,
            Templates = GrantAdministratorDefaults(settings, PermissionCodes.ProjectApplicationBudgetView, PermissionCodes.ProjectApplicationBudgetEdit)
        };

    public static bool IsLegacyProjectApplicationBudgetRole(AuthorizationTemplate role) =>
        role.AutomaticRelationship == AuthorizationActions.CompanyDivisionManager && role.RoleCode is null &&
        (role.Key == LegacyProjectApplicationBudgetRoleKey ||
            role.Key.StartsWith(LegacyProjectApplicationBudgetRoleKey + "-", StringComparison.Ordinal) &&
            Guid.TryParseExact(role.Key.AsSpan(LegacyProjectApplicationBudgetRoleKey.Length + 1), "N", out _));

    public static AuthorizationSettings EnableProjectReportingDefaults(AuthorizationSettings settings)
    {
        if (settings.ProjectReportingDefaultsApplied) return settings;
        const string generalManager = "GeneralManager", assistant = "GeneralManagerAssistant";
        var defaults = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            nameof(UserRole.Administrator), nameof(UserRole.BusinessUnitManager), nameof(UserRole.PlanningManager), generalManager, assistant
        };
        var reportingGrant = new AuthorizationGrant(AuthorizationActions.ProjectReporting, ["company"]);
        var templates = settings.Templates.Select(role => role.RoleCode is { } code && defaults.Contains(code)
            && !role.Grants.Any(grant => grant.Permission == reportingGrant.Permission)
            ? role with { Grants = [.. role.Grants, reportingGrant] }
            : role).ToList();

        foreach (var (code, displayName) in new[] { (generalManager, "总经理"), (assistant, "总经理助理") })
        {
            if (templates.Any(role => string.Equals(role.RoleCode, code, StringComparison.OrdinalIgnoreCase))) continue;
            var key = templates.Any(role => role.Key == code) ? $"{code}-{Guid.NewGuid():N}" : code;
            var name = displayName;
            for (var suffix = 2; templates.Any(role => role.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); suffix++)
                name = $"{displayName}（{suffix}）";
            templates.Add(new(key, name, "查看授权范围内的项目清单和项目报表。", [new(PermissionCodes.ProjectView, ["company"]), reportingGrant], code));
        }
        return settings with { ProjectReportingDefaultsApplied = true, Templates = templates };
    }

    public static AuthorizationSettings EnableUserManagementDefaults(AuthorizationSettings settings)
    {
        if (settings.UserManagementDefaultsApplied) return settings;
        return settings with
        {
            UserManagementDefaultsApplied = true,
            Templates = settings.Templates.Select(role => role.RoleCode == nameof(UserRole.Administrator)
                ? role with { Grants = [..role.Grants, ..UserManagementPermissions
                    .Where(code => !role.Grants.Any(grant => grant.Permission == code))
                    .Select(code => new AuthorizationGrant(code, ["company"]))] }
                : role).ToArray()
        };
    }

    public static AuthorizationSettings EnableDocumentReleaseDefaults(AuthorizationSettings settings)
    {
        if (settings.DocumentReleaseDefaultsApplied) return settings;
        return settings with
        {
            DocumentReleaseDefaultsApplied = true,
            Templates = settings.Templates.Select(role =>
            {
                var scope = role.RoleCode switch
                {
                    nameof(UserRole.BusinessUnitManager) => "division-manager",
                    "MechanicalManager" => "division-member",
                    _ => null
                };
                if (scope is null) return role;
                const string permission = PermissionCodes.DocumentLockEmergencyRelease;
                var current = role.Grants.FirstOrDefault(grant => grant.Permission == permission);
                if (current?.Scopes.Contains(scope) == true) return role;
                var grant = new AuthorizationGrant(permission, [.. (current?.Scopes ?? []), scope]);
                return role with { Grants = [.. role.Grants.Where(item => item.Permission != permission), grant] };
            }).ToArray()
        };
    }

    // Only the new permission is seeded once. Existing prerequisites and later revocations are preserved.
    public static AuthorizationSettings EnableAiWebDefaults(AuthorizationSettings settings) => settings.AiWebDefaultsApplied ? settings : settings with
    {
        AiWebDefaultsApplied = true,
        Templates = settings.Templates.Select(role => role.RoleCode == nameof(UserRole.Administrator) && !role.Grants.Any(g => g.Permission == AiPermissions.Web)
            ? role with { Grants = [..role.Grants, new(AiPermissions.Web, ["company"])] } : role).ToArray()
    };

    public static AuthorizationSettings EnableDingTalkSelfBindingDefaults(AuthorizationSettings settings)
    {
        if (settings.DingTalkSelfBindingDefaultsApplied) return settings;
        var defaultGrant = AuthorizationPolicy.NewRoleDefaultGrants.Single(g => g.Permission == PermissionCodes.DingTalkSelfBind);
        return settings with
        {
            DingTalkSelfBindingDefaultsApplied = true,
            Templates = settings.Templates.Select(role => role.Grants.Any(g => g.Permission == defaultGrant.Permission && g.Scopes.Contains("company"))
                ? role
                : role with { Grants = role.Grants.Where(g => g.Permission != defaultGrant.Permission).Append(defaultGrant).ToArray() }).ToArray()
        };
    }

    public static AuthorizationSettings PreserveLegacyPlatformUser(AuthorizationSettings settings, IReadOnlyList<UserAccount> users)
    {
        var legacy = users.FirstOrDefault(u => u.Username.Equals("admin", StringComparison.OrdinalIgnoreCase));
        if (legacy?.CompanyId is not Guid company || legacy.HasRole("platform_admin") || legacy.HasRole("developer")) return settings;
        var template = new AuthorizationTemplate("legacy-platform-user", "历史平台维护授权", "迁移原有admin账号的平台权限，可在此调整或撤销。", [new(AuthorizationActions.PlatformManage, ["company"]), new("system.login-policy.manage", ["company"])]);
        return settings with { Templates = settings.Templates.Append(template).ToArray(), Assignments = settings.Assignments.Append(new AuthorizationAssignment(Guid.NewGuid(), legacy.Username, template.Key, company, "company")).ToArray() };
    }
    public static AuthorizationSettings Create(RolePermissionDirectory directory, ProjectPermissionSettings positions)
    {
        positions = positions.Normalize();
        var added = AuthorizationActions.Definitions.Select(p => p.Code).Concat(UserManagementPermissions)
            .Concat([PermissionCodes.ProjectChildManagerAssign, PermissionCodes.ProjectCustomPositionAssign])
            .Concat([PermissionCodes.ProjectOriginalBudgetView, ProjectCenterPermissions.GalleryView, PermissionCodes.ProjectGalleryPin, PermissionCodes.OrganizationDelete])
            .Concat(BudgetSummaryAmountEditPermissions).Concat([PermissionCodes.ValidationPlanExport, PermissionCodes.ProjectBudgetExecutionEdit]).Concat([PermissionCodes.ProjectApplicationBudgetView, PermissionCodes.ProjectApplicationBudgetEdit]).ToHashSet();
        var templates = new List<AuthorizationTemplate>();
        foreach (var role in directory.Roles)
        {
            var grants = new Dictionary<string, HashSet<string>>();
            // 仓储目录已解析旧权限；显示用目录不保留格式标记，且可能包含兼容别名。
            // 再次展开会把已关闭的页签和粒度操作恢复为授权，迁移必须保留解析结果。
            var codes = role.Permissions.ToHashSet(StringComparer.Ordinal);
            var admin = role.BaseRole == UserRole.Administrator;
            var platform = role.Role is "platform_admin" or "developer";
            void Add(string permission, params string[] scopes)
            {
                if (!grants.TryGetValue(permission, out var current)) grants[permission] = current = [];
                current.UnionWith(scopes);
            }
            if (role.Role != "Administrator") Add(AuthorizationActions.BusinessNotifications, "company");
            var commercial = role.Role is "SalesManager" or "PresalesEngineer";
            var companyScope = role.Role == "SalesManager" ? "sales-contact" : role.Role == "PresalesEngineer" ? "presales-contact" : "company";
            foreach (var legacy in ProductionMobilePermissions.LegacyLabelCodes.Where(codes.Contains))
                Add(legacy, legacy.StartsWith("production.labels.", StringComparison.Ordinal) ? companyScope : "company");
            foreach (var permission in RolePermissionCatalog.Permissions.Where(p => !p.Hidden && !added.Contains(p.Code)))
            {
                if (!codes.Contains(permission.Code) && !(permission.Code == PermissionCodes.ProjectBudgetView && codes.Contains(PermissionCodes.ProjectContentView))) continue;
                if (admin || permission.Scope != "project" || permission.ProjectAuthorization == "role"
                    || permission.Code == PermissionCodes.ProjectBudgetView && codes.Contains(permission.Code)) Add(permission.Code, permission.Scope == "project" ? companyScope : "company");
                else
                    foreach (var position in positions.Positions.Where(p => p.IsActive))
                        if (positions.Rules.GetValueOrDefault(position.Key, []).Contains(permission.Code)) Add(permission.Code, position.Key);
            }
            // 旧代码中的额外限制转换为模板范围，不再在业务服务重复检查角色。
            if (!admin && codes.Contains(PermissionCodes.ProjectStaffingManage))
                grants[PermissionCodes.ProjectStaffingManage] = role.Role switch
                {
                    "PlanningManager" => ["company"],
                    "BusinessUnitManager" => ["division-manager"],
                    "ProjectManager" => ["project-manager"],
                    _ => ["primary-project-manager", "division-manager"]
                };
            if (role.Role == "ProjectManager")
                foreach (var operation in new[] { ProjectPlanPermissions.Create, ProjectPlanPermissions.Update, ProjectPlanPermissions.Progress,
                    ProjectPlanPermissions.Stage, ProjectPlanPermissions.Reuse, ProjectPlanPermissions.Schedule })
                    if (grants.ContainsKey(operation)) grants[operation] = [AuthorizationRoleProjectScope.AssignedProjects];
            if (!admin && codes.Contains(PermissionCodes.ProjectDesignerAssign))
            {
                Add(PermissionCodes.ProjectDesignerAssign, "project-manager", "MainDesigner", "division-manager");
                if (role.Role == "MechanicalManager") Add(PermissionCodes.ProjectDesignerAssign, "division-member");
            }
            if (!admin)
            {
                foreach (var operation in new[] { PermissionCodes.DocumentLockForceRelease, PermissionCodes.DocumentLockEmergencyRelease })
                    if (codes.Contains(operation)) grants[operation] = ["project-manager", "project-lead"];
                grants.Remove(PermissionCodes.DocumentRecycle);
                grants.Remove(PermissionCodes.ProjectContentReset);
            }
            if (codes.Contains(PermissionCodes.ProjectContentView))
            {
                Add(AuthorizationActions.FinancialBudgetRead, "MainManager", "ChildManager", "MainDesigner", "division-manager");
                Add(AuthorizationActions.FinancialActualRead, "MainManager", "ChildManager", "MainDesigner", "division-manager");
                Add(AuthorizationActions.FinancialBudgetMaintain, "MainDesigner", "division-manager");
                Add(AuthorizationActions.FinancialActualMaintain, "project-manager", "division-manager");
                if (role.Role == "CompanyExecutive")
                { Add(AuthorizationActions.FinancialActualRead, "company"); Add(AuthorizationActions.FinancialActualMaintain, "company"); }
                if (role.Role is "SupplyChain" or "ProcurementSpecialist" or "ProcurementManager") Add(AuthorizationActions.FinancialDepartmentRead, "company");
                Add(AuthorizationActions.FolderView, "company"); Add(AuthorizationActions.FolderDownload, "company");
                if (admin || role.BaseRole == UserRole.Engineer)
                { Add(AuthorizationActions.FolderUpload, "company"); Add(AuthorizationActions.FolderEdit, "company"); }
                else if (commercial) Add(AuthorizationActions.FolderUpload, "commercial-folder");
                if (admin) Add(AuthorizationActions.FolderManage, "company");
                if (codes.Contains(PermissionCodes.DocumentEdit) || codes.Contains("document.archive"))
                    Add(AuthorizationActions.ArchiveSubmit, admin ? ["company"] : ["project-manager", "root-design-lead", "current-designer"]);
            }
            if (role.Role is "PlanningManager" or "Administrator") Add(AuthorizationActions.LaborRatesManage, "company");
            if (role.Role == "StandardizationAssistant" || codes.Contains(PermissionCodes.StorageSettingsManage)) Add(AuthorizationActions.StockSynchronize, "company");
            if (admin || role.Role is "CompanyExecutive" or "PlanningManager") Add(AuthorizationActions.CompanyReporting, "company");
            if (role.Role == "developer") Add(AuthorizationActions.SelfReview, "company");
            if (admin || role.Role == "PlanningManager") Add("project.staffing.replace-self", "company");
            if (codes.Contains(PermissionCodes.ProjectContentView)) Add("project.phase-owners.manage", admin ? ["company"] : ["root-primary-manager", "division-manager"]);
            if (admin || role.Role == "Engineer") Add("release.mechanical", "company");
            if (codes.Contains(PermissionCodes.DrawingReviewSubmit)) Add(AuthorizationActions.ReviewManage, admin ? ["company"] : ["project-manager"]);
            if (admin || platform) Add(AuthorizationActions.ClientLogs, "company");
            if (platform) { Add(AuthorizationActions.PlatformManage, "company"); Add("system.login-policy.manage", "company"); }
            if (role.Role is "Engineer" or "ElectricalEngineer" or "CommissioningEngineer" or "HardwareEngineer" or "MechanicalManager" or "ProcessReviewer" or "Approver" or "TechnicalAssistant" or "StandardizationAssistant") Add(AuthorizationActions.TechnicalCandidate, "company");
            if (codes.Contains(PermissionCodes.ProjectContentView))
            {
                Add("workbench.view.manager", "MainManager", "ChildManager");
                Add("workbench.view.engineer", "MainDesigner", "Engineer");
                Add("workbench.view.division", "division-manager");
                Add("project.record.manage", admin ? ["company"] : ["MainManager", "ChildManager"]);
                Add("project.templates.assign", admin ? ["company"] : ["MainManager", "ChildManager", "division-manager"]);
                Add("project.opl.manage", admin ? ["company"] : ["MainManager"]);
                if (codes.Contains(PermissionCodes.ProjectNameplateEdit))
                {
                    Add("project.nameplate.execution.edit", admin ? ["company"] : ["current-designer"]);
                    Add("project.nameplate.hardware.edit", admin ? ["company"] : ["current-hardware"]);
                }
            }
            if (admin) { Add("material.application.manage-others", "company"); Add("workbench.all", "company"); }
            if (admin || platform) Add("work-hours.manage.company", "company");
            if (role.Role is "TechnicalAssistant" or "BusinessUnitManager") Add("work-hours.manage.department", "company");
            if (role.Role is "TechnicalAssistant" or "ProductionAssistant" or "SalesAssistant") Add("work-hours.roster.manage", "company");
            if (role.Role == "developer") Add("drawing-review.task.override", "company");
            var views = new Dictionary<string, string[]>
            {
                ["division"] = ["BusinessUnitManager"], ["manager"] = ["ProjectManager"],
                ["engineer"] = ["Engineer", "HardwareEngineer", "ElectricalEngineer", "CommissioningEngineer", "MechanicalManager", "TechnicalAssistant", "PresalesEngineer"],
                ["procurement"] = ["SupplyChain", "ProcurementManager", "ProcurementSpecialist"],
                ["production"] = ["ProductionManager", "ProductionAssistant", "ProductionViewer", "MachiningSupervisor", "AssemblySupervisor", "AssemblyFitter", "AssemblyElectrician", "ElectricalSupervisor"],
                ["sales"] = ["SalesManager", "SalesAssistant"], ["quality"] = ["QualityManager", "QualityInspector"]
            };
            foreach (var view in views) if (admin || view.Value.Contains(role.Role)) Add("workbench.view." + view.Key, "company");
            templates.Add(new(role.Role, role.Name, role.Description, grants.Where(g => g.Value.Count > 0).Select(g => new AuthorizationGrant(g.Key, g.Value.Order().ToArray())).ToArray(), role.Role));
        }
        var readCodes = new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, "project.tab.overview.view", "project.tab.project-plan.view", "project.tab.documents.view", "project.tab.bom.view", "project.tab.release.view", "project.plan.view", "document.view", "bom.mechanical.row.view", "bom.electrical.row.view", "release.view", AuthorizationActions.FolderView };
        templates.Add(new("project-reader", "项目查阅", "仅查看指定项目的计划、图档、BOM和发布内容，不含下载和财务数据。", readCodes.Select(c => new AuthorizationGrant(c, ["company"])).ToArray(), ProjectAssignable: true));
        return new(1, templates, [], positions.Positions, DateTimeOffset.UtcNow);
    }
}
