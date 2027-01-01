namespace Upton.Pdm.Domain;

// 授权数据是唯一来源；角色名称只用于匹配成员，不包含任何隐含业务特权。
public sealed record AuthorizationGrant(string Permission, IReadOnlyList<string> Scopes);
public sealed record AuthorizationTemplate(string Key, string Name, string Description,
    IReadOnlyList<AuthorizationGrant> Grants, string? RoleCode = null, bool IsActive = true, bool ProjectAssignable = false)
{
    public IReadOnlyList<string>? ProjectPositionKeys { get; init; }
    public string? AutomaticRelationship { get; init; }
    public string? CategoryId { get; init; }
}

public sealed record AuthorizationRoleCategory(string Id, string Name)
{
    public static IReadOnlyList<AuthorizationRoleCategory> Defaults { get; } =
    [
        new("management", "管理"),
        new("sales", "营销"),
        new("finance", "财务"),
        new("division", "事业部"),
        new("production", "生产"),
        new("purchasing", "采购"),
        new("quality", "质量")
    ];
}
public sealed record AuthorizationAssignment(Guid Id, string Username, string TemplateKey,
    Guid CompanyId, string Scope, Guid? TargetId = null);
public sealed record AuthorizationSettings(long Revision, IReadOnlyList<AuthorizationTemplate> Templates,
    IReadOnlyList<AuthorizationAssignment> Assignments, IReadOnlyList<ProjectPositionDefinition> Positions,
    DateTimeOffset MigratedAt, bool RolesUnified = false)
{
    public IReadOnlyList<AuthorizationRoleCategory>? RoleCategories { get; init; }
    public bool DingTalkSelfBindingDefaultsApplied { get; init; }
    public bool AiWebDefaultsApplied { get; init; }
    public bool UserManagementDefaultsApplied { get; init; }
    public bool DocumentReleaseDefaultsApplied { get; init; }
    public bool MaterialValidationDefaultsApplied { get; init; }
    public bool HistoricalProjectImportDefaultsApplied { get; init; }
    public bool HistoricalProjectImportPlanningDefaultsApplied { get; init; }
    public bool OriginalBudgetViewDefaultsApplied { get; init; }
    public bool BudgetSummaryAmountEditDefaultsApplied { get; init; }
    public bool ProjectBudgetExecutionEditDefaultsApplied { get; init; }
    public bool GalleryViewDefaultsApplied { get; init; }
    public bool GalleryPinDefaultsApplied { get; init; }
    public bool GalleryAssistantDefaultsApplied { get; init; }
    public bool OrganizationDeleteDefaultsApplied { get; init; }
    public bool GageDefaultsApplied { get; init; }
    public bool DesignToolsUnifiedApplied { get; init; }
    public bool ProcessInspectionDefaultsApplied { get; init; }
    public bool ApprovalNodePermissionsApplied { get; init; }
    public bool IndependentStaffingApplied { get; init; }
    public bool ValidationPlanExportDefaultsApplied { get; init; }
    public bool ProjectDingTalkBindingDefaultsApplied { get; init; }
    public bool ProjectDingTalkBindingAdministratorDefaultsApplied { get; init; }
    public bool WorkHoursSettingsDefaultsApplied { get; init; }
    public bool NotificationReminderDefaultsApplied { get; init; }
    public bool ProjectMemberTodoDefaultsApplied { get; init; }
    public bool StockPurchaseCycleViewDefaultsApplied { get; init; }
    public bool ProjectApplicationPresalesDefaultsApplied { get; init; }
    public bool BudgetAdditionDefaultsApplied { get; init; }
    public bool ProjectApplicationPresalesMaintenanceDefaultsApplied { get; init; }
    public bool ProjectManagerClaimDefaultsApplied { get; init; }
    public bool ProductCategoryDefaultsApplied { get; init; }
    public bool HistoricalBomSyncDefaultsApplied { get; init; }
    public bool HistoricalBomDetailDefaultsApplied { get; init; }
    public bool BomMasterApplyDefaultsApplied { get; init; }
    public bool PurchaseCostDefaultsApplied { get; init; }
    public bool BudgetPurchaseCorrectionDefaultsApplied { get; init; }
    public bool ProcurementReturnDefaultsApplied { get; init; }
    public bool BomPurchaseReleaseDefaultsApplied { get; init; }
    public bool BomEntryOptionsDefaultsApplied { get; init; }
    public bool ProductionFlowControlDefaultsApplied { get; init; }
    public bool ProductionPackageControlDefaultsApplied { get; init; }
    public bool ProductionStatusViewDefaultsApplied { get; init; }
    public bool SupplyFollowDefaultsApplied { get; init; }
    public bool SelfBoardDefaultsApplied { get; init; }
    public bool SupplyDetailDefaultsApplied { get; init; }
    public bool ProductionCenterViewDefaultsApplied { get; init; }
    public bool WorkshopDefaultsApplied { get; init; }
    public bool ElectricalReleaseDefaultsApplied { get; init; }
    public bool ElectricalDrawingUploadDefaultsApplied { get; init; }
    public bool ElectricalDrawingReleaseDefaultsApplied { get; init; }
    public bool ElectricalApprovalDefaultsApplied { get; init; }
    public bool SparePartPriceViewDefaultsApplied { get; init; }
    public bool ProjectApplicationBudgetDefaultsApplied { get; init; }
    public bool ProjectReportingDefaultsApplied { get; init; }
    public bool GrrPermissionRetired { get; init; }
    public bool ProjectRiskPermissionsRetired { get; init; }
    public bool ProductionLabelPermissionsUnified { get; init; }
}

public static class AuthorizationActions
{
    public const string CompanyDivisionManager = "company-division-manager";
    private const string CompanyScopePrefix = "company:";

    public static string CompanyScope(Guid companyId) => CompanyScopePrefix + companyId.ToString("D");

    public static bool TryGetCompanyScope(string? scope, out Guid companyId)
    {
        companyId = Guid.Empty;
        return scope is not null && scope.StartsWith(CompanyScopePrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(scope.AsSpan(CompanyScopePrefix.Length), "D", out companyId)
            && companyId != Guid.Empty;
    }

    public const string FinancialBudgetRead = "financial.budget.read";
    public const string FinancialActualRead = "financial.actual.read";
    public const string FinancialBudgetMaintain = "financial.budget.maintain";
    public const string FinancialActualMaintain = "financial.actual.maintain";
    public const string FinancialDepartmentRead = "financial.department.read";
    public const string LaborRatesManage = "financial.labor-rates.manage";
    public const string StockSynchronize = "stock.synchronize";
    public const string CompanyReporting = "reporting.company.view";
    public const string ProjectReporting = "reporting.project.view";
    public const string SelfReview = "drawing-review.self-review";
    public const string ReviewManage = "drawing-review.manage";
    public const string BusinessNotifications = "notifications.business.receive";
    public const string ClientLogs = "system.client-logs.view";
    public const string PlatformManage = "system.platform.manage";
    public const string ProjectDingTalkBindingManage = "project.dingtalk.binding.manage";
    public const string ProjectPhaseOwnersManage = "project.phase-owners.manage";
    public const string TechnicalCandidate = "project.staffing.candidate";
    public const string ArchiveSubmit = "document.archive.submit";
    public const string FolderView = "folder.view";
    public const string FolderDownload = "folder.download";
    public const string FolderUpload = "folder.upload";
    public const string FolderEdit = "folder.edit";
    public const string FolderManage = "folder.manage";

    public static IReadOnlyList<PermissionDefinition> Definitions { get; } = new[]
    {
        new PermissionDefinition("project.templates.assign", "分配已批准的项目岗位模板", "项目分工", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("project.record.manage", "维护项目记录", "项目管理", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("project.opl.manage", "管理项目全部OPL", "项目OPL", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("project.nameplate.execution.edit", "维护铭牌机械信息", "项目铭牌", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("project.nameplate.hardware.edit", "维护和确认铭牌电气信息", "项目铭牌", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("drawing-review.task.override", "接管未分配给本人的审图任务", "图纸审核", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("material.application.manage-others", "管理他人的料号申请", "料品管理", Sensitive: true) { Scope = "system" },
        new PermissionDefinition("work-hours.manage.company", "管理公司工时", "工时管理", Sensitive: true) { Scope = "system" },
        new PermissionDefinition("work-hours.manage.department", "管理本部门工时", "工时管理", Sensitive: true) { Scope = "system" },
        new PermissionDefinition("work-hours.roster.manage", "按所属事业部处理工时", "工时管理", "与部门工时管理权限配合，按所属事业部核定提醒和更正范围。", Sensitive: true) { Scope = "system" },
        new PermissionDefinition("workbench.all", "查看全部工作台视角", "项目工作台", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("workbench.view.division", "使用事业部工作台视角", "项目工作台", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("workbench.view.manager", "使用项目经理工作台视角", "项目工作台", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("workbench.view.engineer", "使用工程师工作台视角", "项目工作台", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("workbench.view.procurement", "使用采购工作台视角", "项目工作台", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("workbench.view.production", "使用生产工作台视角", "项目工作台", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("workbench.view.sales", "使用销售工作台视角", "项目工作台", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("workbench.view.quality", "使用质量工作台视角", "项目工作台", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("project.staffing.replace-self", "转让项目经理权限", "项目分工",
            "允许当前主项目经理将主负责人转让给符合条件的人员，仍须具备配置项目经理与设计负责人权限。", Sensitive: true) { Scope = "project" },
        new PermissionDefinition(ProjectPhaseOwnersManage, "配置项目阶段负责人", "项目分工", "在获授权项目维护阶段负责人，须已指定执行单位并有项目写入权限，无需分配设计人员权限。", Sensitive: true) { Scope = "project" },
        new PermissionDefinition("release.mechanical", "发布标准件／非标件", "审批发布", Sensitive: true) { Scope = "project" },
        new PermissionDefinition(FinancialBudgetRead, "查看项目预算金额", "财务数据范围"),
        new PermissionDefinition(FinancialActualRead, "查看项目实际成本", "财务数据范围"),
        new PermissionDefinition(FinancialBudgetMaintain, "维护设计预算评估", "财务数据范围", "作为设计预算评估和工时评估单价维护的前置权限。", Sensitive: true) { Action = "edit" },
        new PermissionDefinition(FinancialActualMaintain, "维护项目实际成本", "财务数据范围", Sensitive: true),
        new PermissionDefinition(FinancialDepartmentRead, "查看所属部门财务明细", "财务数据范围"),
        new PermissionDefinition(LaborRatesManage, "维护工时单价", "财务数据范围", Sensitive: true),
        new PermissionDefinition(StockSynchronize, "立即同步常备物料", "常备物料", Sensitive: true) { Dependencies = [PermissionCodes.StockView] },
        new PermissionDefinition(ProjectReporting, "查看项目报表", "项目报表",
            "打开项目报表，按本人管理的部门或主要所属部门查看已授权项目。预算等数据仍须具备相应查看权限。", Sensitive: true)
        {
            Dependencies = [PermissionCodes.ProjectView],
            Routes = [new("GET", "/api/project-report")]
        },
        new PermissionDefinition(CompanyReporting, "查看公司项目报表", "项目报表",
            "将项目报表的部门范围扩大到当前公司。仍须获授查看项目报表及对应项目的查看权限。"),
        new PermissionDefinition(SelfReview, "审核本人图纸", "图纸审核", "独立授权；未授权时禁止审核本人图纸。", true),
        new PermissionDefinition(ReviewManage, "管理他人图纸审核任务", "图纸审核", Sensitive: true),
        new PermissionDefinition(BusinessNotifications, "接收业务消息和待办", "消息中心"),
        new PermissionDefinition(ClientLogs, "查看客户端诊断日志", "系统设置", Sensitive: true),
        new PermissionDefinition("system.login-policy.manage", "维护登录安全策略", "系统设置", Sensitive: true),
        new PermissionDefinition(PlatformManage, "管理跨公司平台", "系统设置", Sensitive: true),
        new PermissionDefinition(TechnicalCandidate, "可被分配为设计人员", "项目分工"),
        new PermissionDefinition(ArchiveSubmit, "提交项目图档存档", "项目图档", Sensitive: true),
        new PermissionDefinition(FolderView, "目录默认查看", "目录默认权限"),
        new PermissionDefinition(FolderDownload, "目录默认下载", "目录默认权限"),
        new PermissionDefinition(FolderUpload, "目录默认上传", "目录默认权限", Sensitive: true),
        new PermissionDefinition(FolderEdit, "目录默认编辑", "目录默认权限", Sensitive: true),
        new PermissionDefinition(FolderManage, "管理目录权限", "目录默认权限", Sensitive: true)
    }.Select(p => p with { Scope = p.Scope == "project" || p.Code.StartsWith("financial.") || p.Code.StartsWith("folder.") || p.Code.StartsWith("drawing-review.") || p.Code == ArchiveSubmit ? "project" : "system",
        Action = p.Action == "other" ? FunctionPermissionCatalog.Action(p.Code, p.Name) : p.Action,
        ProjectAuthorization = "role" }).Select(p => p.Scope == "project" ? p with { Dependencies = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView] } : p).ToArray();

    public static IReadOnlyDictionary<string, string> Scopes { get; } = new Dictionary<string, string>
    {
        ["company"] = "授权公司／项目范围内全部", ["MainManager"] = "本人担任主项目经理（含子项目）",
        [AuthorizationRoleProjectScope.AssignedProjects] = "按项目分工限制",
        [AuthorizationRoleProjectScope.MainAndChildren] = "负责的主项目及其子项目",
        [AuthorizationRoleProjectScope.DirectProjects] = "仅直接分工的项目",
        ["ChildManager"] = "本人担任子项目负责人", ["MainDesigner"] = "本人担任主设计（含子项目）",
        ["Engineer"] = "本人被分配为设计人员／电气硬件", ["Other"] = "未担任项目岗位的人员（历史规则）",
        ["primary-project-manager"] = "当前项目主项目经理", ["root-primary-manager"] = "主项目主项目经理（含子项目）",
        ["project-manager"] = "当前项目经理或协同经理", ["project-designer"] = "当前项目主设计或设计人员",
        ["current-designer"] = "当前项目设计人员", ["root-design-lead"] = "仅主项目主设计", ["current-hardware"] = "当前项目电气硬件负责人", ["project-lead"] = "当前项目主设计",
        ["division-manager"] = "本人管理的执行事业部", ["division-member"] = "本人所属执行事业部",
        [CompanyDivisionManager] = "当前公司事业部主要或协同负责人",
        ["sales-contact"] = "本人负责销售的项目", ["presales-contact"] = "本人负责售前的项目",
        ["commercial-folder"] = "售前／客户资料目录", ["release-folder"] = "发布资料目录"
    };
}
