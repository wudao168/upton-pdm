using System.Text.RegularExpressions;

namespace Upton.Pdm.Domain;

public sealed record FunctionRoute(string Method, string Path)
{
    public bool ProjectAuthorizedByHandler { get; init; }
    internal bool ReadOnlyPost { get; init; }
    internal bool IsReadOnly => Method is "GET" or "HEAD" || Method == "POST" && ReadOnlyPost;
}

/// <summary>功能、权限依赖和接口操作在此声明一次，两种授权页面共用此目录。</summary>
public static class FunctionPermissionCatalog
{
    public const string SchemaMarker = "system.permission-profile.v2";
    public const string ProjectMemberTodoView = "project.member-todo.view";
    public static bool RequiresExplicitGrant(string code) => code is PermissionCodes.MaterialRelationActivity
        or PermissionCodes.MaterialCodeApprove or PermissionCodes.ReleaseNodeApprove
        or "release.outside.create" or "release.finalize"
        or PermissionCodes.ElectricalDrawingUpload
        or ElectricalDrawingReleasePermissions.View or ElectricalDrawingReleasePermissions.Submit or ElectricalDrawingReleasePermissions.Final
        or PermissionCodes.ProjectChildManagerAssign or PermissionCodes.ProjectCustomPositionAssign or PermissionCodes.ProjectManagerClaim
        or PermissionCodes.ProductionFlowControl or PermissionCodes.ProductionStatusView or PermissionCodes.BomEntryOptionsManage
        or PermissionCodes.ProductionTrackingManage or PermissionCodes.ProductionPackageCancel or PermissionCodes.ProductionTrackingSettings
        or PermissionCodes.ProjectApplicationBudgetAdd or PermissionCodes.ProjectBudgetAdjustmentReceive
        or PermissionCodes.ProjectApplicationBudgetView or PermissionCodes.ProjectApplicationBudgetEdit or PermissionCodes.ProjectApplicationPresalesConfirm or AuthorizationActions.ProjectReporting
        or PermissionCodes.ProjectApplicationPresalesMaintain or PermissionCodes.ProductCategoryManage
        or PermissionCodes.ProjectBudgetExecutionEdit or ProjectMemberTodoView
        or PermissionCodes.HistoricalBomSync or PermissionCodes.HistoricalBomDetail or PermissionCodes.MaterialValidationManage or PermissionCodes.MaterialRelationDelete or PermissionCodes.EngineeringKitDelete or PermissionCodes.ProjectBudgetAssessmentEdit
        or PermissionCodes.ProjectBudgetPurchaseCorrectionEdit or PermissionCodes.BomMasterApply
        or PermissionCodes.ProjectProcurementReturnEdit
        or PurchaseCostPermissions.StandardView or PurchaseCostPermissions.Manage
        or PermissionCodes.ProjectOriginalBudgetView
        or PermissionCodes.ProjectMaterialBudgetAmountEdit or PermissionCodes.ProjectMaterialActualAmountEdit
        or PermissionCodes.ProjectLaborBudgetAmountEdit or PermissionCodes.ProjectLaborActualAmountEdit
        or ProjectCenterPermissions.GalleryView
        or PermissionCodes.ProjectGalleryPin
        or PermissionCodes.OrganizationDelete
        or DesignToolsPermissions.Use
        or PermissionCodes.WorkHoursSettingsManage or PermissionCodes.NotificationRemindersManage
        or PermissionCodes.UserDeactivate or PermissionCodes.UserDelete or PermissionCodes.ProjectHistoricalImport
        or AuthorizationActions.ProjectDingTalkBindingManage
        || ProjectFileFormPermissions.RequiresExplicitGrant(code)
        || code is ProductionCenterPermissions.SupplyView or ProductionCenterPermissions.SupplyFollow
        || code == ProductionCenterPermissions.SelfBoardView
        || ProductionCenterPermissions.SupplyDetailCodes.Contains(code)
        || ProductionCenterPermissions.NewCodes.Contains(code)
        || WorkshopPermissions.Codes.Contains(code)
        || ElectricalReleasePermissions.Codes.Contains(code)
        || ElectricalApprovalPermissions.Codes.Contains(code)
        || ProductionMobilePermissions.RequiresExplicitGrant(code)
        || QualityReviewPermissions.RequiresExplicitGrant(code)
        || code.StartsWith("spare-parts.", StringComparison.Ordinal)
        || code.StartsWith("purchase-analysis.", StringComparison.Ordinal)
        || code.StartsWith("ai.", StringComparison.Ordinal)
        || code.StartsWith("project.expense.", StringComparison.Ordinal)
        || code.StartsWith("project.bonus.", StringComparison.Ordinal)
        || code.StartsWith("stock.", StringComparison.Ordinal) && code != AuthorizationActions.StockSynchronize;
    public static IReadOnlyList<PermissionDefinition> Build(IReadOnlyList<PermissionDefinition> existing)
    {
        var result = existing.Select(Describe).ToList();
        result.AddRange(AuthorizationActions.Definitions);
        result.Add(new(AuthorizationActions.ProjectDingTalkBindingManage, "管理项目钉钉群绑定", "项目信息",
            "生成主项目绑定指令、绑定或解除项目群，以及重发群入口。", Sensitive: true)
        {
            Scope = "project", Action = "edit", ProjectAuthorization = "role",
            Dependencies = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("information")],
            Routes = [
                new("PUT", "/api/projects/{projectId:guid}/dingtalk") { ProjectAuthorizedByHandler = true },
                new("POST", "/api/projects/{projectId:guid}/dingtalk/binding-command") { ProjectAuthorizedByHandler = true },
                new("POST", "/api/projects/{projectId:guid}/dingtalk/entry") { ProjectAuthorizedByHandler = true }
            ]
        });
        result.AddRange([
            new(PermissionCodes.BomMasterApply, "申请一级 BOM 料号", "项目内容",
                "批量或单独申请主项目、子项目的一级 BOM 料号，自动核对并关联可唯一匹配的历史料号，重试原一级申请。", Sensitive: true)
            {
                Scope = "project", Action = "create", ProjectAuthorization = "role",
                Dependencies = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("bom"), ProjectCenterPermissions.Write],
                Routes = [
                    new("POST", "/api/projects/{projectId:guid}/bom-headers/apply-master") { ProjectAuthorizedByHandler = true },
                    new("POST", "/api/projects/{projectId:guid}/bom-headers/Master/retry-automatic") { ProjectAuthorizedByHandler = true }
                ]
            },
            new(PermissionCodes.NotificationRemindersManage, "设置公司消息提醒", "系统设置",
                "设置当前授权公司的默认提醒渠道和消息类型。", Sensitive: true)
                { Scope = "company", Action = "edit", Routes = [new("PUT", "/api/notification-reminders/popup/company")] },
            new(PermissionCodes.WorkHoursSettingsManage, "维护工时设置", "系统设置",
                "在当前授权公司设置参与填报部门、应填人员及生效规则，查看对应修改记录。", Sensitive: true)
                { Scope = "company", Action = "edit", Routes = [
                    new("GET", "/api/work-hours/settings"),
                    new("PUT", "/api/work-hours/settings"),
                    new("PUT", "/api/work-hours/settings/requirements")
                ] },
            new(PermissionCodes.ProjectGalleryPin, "置顶图库媒体", "项目图库", "在获准查看的项目图库目录中置顶或取消置顶媒体。", Sensitive: true)
                { Scope = "project", Action = "edit", ProjectAuthorization = "role", Dependencies = [ProjectCenterPermissions.GalleryView],
                    Routes = [new("POST", "/api/projects/{projectId}/gallery/pin"), new("POST", "/api/projects/{projectId}/gallery/unpin")] },
            new(PermissionCodes.ProductionFlowControl, "暂停、恢复与取消生产", "生产跟踪", "在授权项目中暂停或恢复整包、生产批次及需求。单项及批量取消还需分配非标件自制与外协权限，整包取消单独授权。", Sensitive: true)
                { Scope = "project", Action = "edit", ProjectAuthorization = "role",
                    Dependencies = [PermissionCodes.ProjectContentView],
                    Routes = [
                        new("POST", "/api/production-tracking/releases/{id:guid}/batch-controls") { ProjectAuthorizedByHandler = true },
                        new("POST", "/api/production-tracking/releases/{id:guid}/cancel-unassigned-demand") { ProjectAuthorizedByHandler = true }
                    ] },
            // 整包预览和提交共用路由，服务层按实际发布包及所选动作分别核验项目授权。
            new(PermissionCodes.ProductionTrackingManage, "转线下执行与重新纳入制造跟踪", "生产跟踪",
                "将授权项目的发布包转线下执行，或重新纳入制造中心跟踪。", Sensitive: true)
                { Scope = "project", Action = "edit", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectContentView] },
            new(PermissionCodes.ProductionPackageCancel, "取消发布包剩余生产需求", "生产跟踪",
                "取消授权项目中整包剩余的生产需求，保留发布记录和已发生的实绩。", Sensitive: true)
                { Scope = "project", Action = "edit", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectContentView] },
            new(PermissionCodes.ProductionTrackingSettings, "设置公司制造流程跟踪", "生产跟踪",
                "查看和设置当前公司新发布的制造任务是否自动纳入跟踪，不改变既有发布包。", Sensitive: true)
                { Scope = "company", Action = "edit", Routes = [
                    new("GET", "/api/production-tracking/settings"),
                    new("PUT", "/api/production-tracking/settings")
                ] },
            new(PermissionCodes.BomEntryOptionsManage, "维护BOM属性候选项", "标准件／非标件BOM", "维护当前公司的材质、表面处理和热处理候选项。", Sensitive: true)
                { Scope = "company", Action = "edit", Dependencies = [PermissionCodes.ProjectView], Routes = [new("PUT", "/api/bom-entry-options/{projectId:guid}")] },
            new(PermissionCodes.ProjectHistoricalImport, "导入历史项目", "项目管理", "在当前公司按原项目号、设备型号和序列号整批导入项目。", Sensitive: true)
                { Scope = "company", Action = "create", Dependencies = [PermissionCodes.ProjectView], Routes = [new("POST", "/api/projects/history/import")] },
            new(PermissionCodes.ProjectExpenseView, "查看费用申请", "费用申请", "按申请人、审批或抄送关系及财务数据范围显示。", Sensitive: true)
                { Scope = "project", Action = "view", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("budget")] },
            new(PermissionCodes.ProjectExpenseSubmit, "发起费用申请", "费用申请", "预览、保存、提交及撤回本人申请。", Sensitive: true)
                { Scope = "project", Action = "edit", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectExpenseView, ProjectCenterPermissions.Write] },
            new(PermissionCodes.ProjectExpenseApprove, "审批费用申请", "费用申请", "仅在本人可签的当前节点查看该单金额并审批。其他单据和审批后的金额仍按实际费用查看权限显示。", Sensitive: true)
                { Scope = "project", Action = "edit", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectExpenseView] },
            new(PermissionCodes.ProjectBonusView, "查看项目奖金", "项目奖金", "查看本人分配及所参与的评分、审批和发放事项。", Sensitive: true)
                { Scope = "project", Action = "view", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("budget")] },
            new(PermissionCodes.ProjectBonusManage, "维护项目奖金分配", "项目奖金", "查看完整分配、发起、撤回及提交项目奖金。", Sensitive: true)
                { Scope = "project", Action = "edit", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectBonusView, ProjectCenterPermissions.Write] },
            new(PermissionCodes.ProjectBonusHistoryView, "查看奖金历史分配", "项目奖金", Sensitive: true)
                { Scope = "project", Action = "view", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectBonusView] },
            new(PermissionCodes.ProjectBonusScore, "填写项目奖金评分", "项目奖金", "处理已分配给本人的部门评分任务。", Sensitive: true)
                { Scope = "project", Action = "edit", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectBonusView, ProjectCenterPermissions.Write] },
            new(PermissionCodes.ProjectBonusApprove, "审批项目奖金", "项目奖金", "处理已分配给本人的当前审批节点。", Sensitive: true)
                { Scope = "project", Action = "edit", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectBonusView, PermissionCodes.ApprovalDecide, ProjectCenterPermissions.Write] },
            new(PermissionCodes.ProjectBonusPay, "登记项目奖金发放", "项目奖金", "由当前发放节点的有效人员登记批准金额。", Sensitive: true)
                { Scope = "project", Action = "edit", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectBonusView, ProjectCenterPermissions.Write] },
            new(PermissionCodes.StockView, "查看常备物料", "常备物料") { Action = "view", Dependencies = [PermissionCodes.StandardLibraryView] },
            new(PermissionCodes.StockPurchaseCycleView, "查看常备件采购周期", "常备物料",
                "查看授权公司常备件的周期筛选、采购日期和次数、间隔及评价。") { Scope = "company", Action = "view", Dependencies = [PermissionCodes.StockView] },
            new(PermissionCodes.StockManage, "维护常备物料", "常备物料", "收录、取消常备及维护U9C库存规划。", Sensitive: true)
                { Action = "edit", Dependencies = [PermissionCodes.StockView, PermissionCodes.StandardLibraryManage] },
            new(PermissionCodes.StockSettingsManage, "维护常备物料设置", "常备物料", "配置自动回读和低库存提醒。", Sensitive: true)
                { Action = "edit", Dependencies = [PermissionCodes.StockView] },
            new(PermissionCodes.StockLowInventoryNotify, "接收低库存提醒", "常备物料", Sensitive: true)
                { Action = "notify", Dependencies = [PermissionCodes.StockView, AuthorizationActions.BusinessNotifications] }
        ]);
        foreach (var tab in ProjectCenterPermissions.Tabs)
            result.Add(new(ProjectCenterPermissions.Tab(tab.Key), $"查看{tab.Name}页签", "项目中心页签", "单独控制项目中心页签入口及对应内容的查看。", Sensitive: tab.Key == ProjectCenterPermissions.GalleryKey)
            { Scope = "project", Action = "view", ProjectAuthorization = "role", Dependencies = tab.Key is "overview" or "records" ? [PermissionCodes.ProjectView] : [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView] });
        result.Add(new(ProjectMemberTodoView, "查看其他项目成员待办", "项目中心页签", "在已授权的项目范围内查看其他成员的当前待办明细。各业务来源仍按原有查看权限过滤。", Sensitive: true)
        { Scope = "project", Action = "view", ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("overview")] });
        foreach (var operation in new[] { (ProjectCenterPermissions.Write, "允许项目业务操作", "edit"), (ProjectCenterPermissions.Download, "下载项目文件", "download"), (ProjectCenterPermissions.Export, "导出项目数据", "export"), (ProjectCenterPermissions.Print, "打印项目资料", "print") })
            result.Add(new(operation.Item1, operation.Item2, "项目中心操作", "仍须同时具备对应功能、项目分工和流程权限。")
            { Scope = "project", Action = operation.Item3, ProjectAuthorization = "role", Dependencies = [PermissionCodes.ProjectContentView] });
        result.Add(new(ProjectCenterPermissions.SchemaMarker, "项目中心权限配置格式", "系统内部") { Hidden = true });
        // 新功能在这里声明一次（legacy 传 null），两类设置和接口校验自动接入，默认不授权。
        void Add(string code, string name, string module, string? legacy, bool allPositions, params FunctionRoute[] routes) => result.Add(new(code, name, module)
        {
            Scope = "project", Action = Action(code, name), LegacyPermission = legacy,
            ProjectAuthorization = "position", LegacyAllPositions = allPositions,
            Dependencies = [PermissionCodes.ProjectContentView], Routes = routes
        });
        FunctionRoute Route(string method, string path) => new(method, "/api" + path);
        result.Add(new(PermissionCodes.OrganizationDelete, "删除组织部门", "系统设置", "删除当前管理公司内未被人员、下级组织或业务数据引用的组织部门。", Sensitive: true)
        {
            Scope = "company", Action = "delete", Dependencies = [PermissionCodes.OrganizationSettingsManage],
            Routes = [Route("GET", "/organization-units/{unitId}/deletion-readiness"), Route("DELETE", "/organization-units/{unitId}")]
        });
        result.Add(new(PermissionCodes.UserDeactivate, "停用人员账号", "人员管理", "停用当前管理公司内的账号并使其会话失效。", Sensitive: true)
        {
            Action = "edit", Dependencies = [PermissionCodes.OrganizationSettingsManage, PermissionCodes.RoleSettingsEdit],
            Routes = [Route("PUT", "/users/{username}/deactivate")]
        });
        result.Add(new(PermissionCodes.UserDelete, "删除人员账号", "人员管理", "永久删除当前管理公司内未被系统引用的账号。", Sensitive: true)
        {
            Action = "delete", Dependencies = [PermissionCodes.OrganizationSettingsManage, PermissionCodes.RoleSettingsEdit],
            Routes = [Route("DELETE", "/users/{username}")]
        });
        result.Add(new(PermissionCodes.MaterialRelationActivity, "停用及启用关联配置", "料品管理", "控制已发布关联配置是否用于新增选配。", Sensitive: true)
        {
            Action = "edit", Dependencies = [PermissionCodes.MaterialRelationView, PermissionCodes.MaterialRelationPublish],
            Routes = [Route("PUT", "/material-relations/templates/{templateId}/active")]
        });
        result.Add(new(PermissionCodes.HistoricalBomDetail, "同步历史项目 BOM 明细", "项目中心",
            "核对、导入或撤销当前公司历史项目三类 BOM 明细，按项目和专业校验，不写入 U9C。", Sensitive: true)
        {
            Scope = "company", Action = "edit", Dependencies = [PermissionCodes.MaterialView, PermissionCodes.ProjectView, PermissionCodes.ProjectContentView],
            Routes = new[] { "targets", "preview", "confirm", "undo", "jobs", "progress" }
                .Select(path => Route("POST", "/bom-history/details/" + path)).ToArray()
        });
        result.Add(new(PermissionCodes.HistoricalBomSync, "同步历史项目 BOM 料号", "料品管理",
            "在当前公司和有表头维护权限的项目内批量核对、关联 U9C 既有料号，管理本人批次，逐类确认无旧号后允许后续取号。关联不修改 U9C、BOM 明细和发布记录。", Sensitive: true)
        {
            Scope = "company", Action = "edit", Dependencies = [PermissionCodes.MaterialView, PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.BomEdit],
            Routes = [Route("POST", "/materials/bom-headers/history/targets"), Route("POST", "/materials/bom-headers/history/preview"),
                Route("POST", "/materials/bom-headers/history/confirm"),
                Route("POST", "/materials/bom-headers/history/jobs"),
                Route("POST", "/materials/bom-headers/history/jobs/latest"),
                Route("POST", "/materials/bom-headers/history/jobs/{id}"),
                Route("POST", "/materials/bom-headers/history/jobs/{id}/pause"),
                Route("POST", "/materials/bom-headers/history/jobs/{id}/resume"),
                Route("POST", "/materials/bom-headers/history/jobs/{id}/retry"),
                Route("POST", "/materials/bom-headers/history/protection/preview"),
                Route("POST", "/materials/bom-headers/history/protection/confirm")]
        });
        result.Add(new(PermissionCodes.MaterialValidationManage, "维护料品验证关联", "料品管理", "维护当前公司的料品与验证检查项关联。", Sensitive: true)
        {
            Action = "edit", Dependencies = [PermissionCodes.MaterialView],
            Routes = [Route("PUT", "/materials/{materialId}/validation-links")]
        });
        result.Add(new(PermissionCodes.MaterialRelationDelete, "删除关联配置草稿", "料品管理", "删除从未发布且没有引用的关联配置。", Sensitive: true)
        {
            Action = "delete", Dependencies = [PermissionCodes.MaterialRelationView, PermissionCodes.MaterialRelationManage],
            Routes = [Route("DELETE", "/material-relations/templates/{templateId}")]
        });
        result.Add(new(PermissionCodes.EngineeringKitDelete, "删除料品套件草稿", "标准库", "删除从未发布且没有引用的料品套件。", Sensitive: true)
        {
            Action = "delete", Dependencies = [PermissionCodes.StandardLibraryView, PermissionCodes.StandardLibraryManage],
            Routes = [Route("DELETE", "/engineering-kits/{kitId}")]
        });
        foreach (var item in new[] { ("create", "创建项目计划", "POST", "/generate"), ("update", "编辑项目计划", "PUT", ""), ("delete", "清空项目计划", "DELETE", ""), ("baseline", "单独建立计划基线（旧版）", "POST", "/baseline"), ("submit", "提交首版计划基线", "POST", "/submit-baseline"), ("progress", "维护任务进度", "PUT", "/tasks/{taskId}/progress"), ("stage", "维护项目阶段", "PUT", "/stage"), ("reuse", "复用项目计划", "POST", "/reuse"), ("schedule", "补充阶段计划", "POST", "/stage-schedule"), ("change", "提交计划变更", "POST", "/change-request"), ("change-complete", "提交变更计划基线", "POST", "/submit-baseline"), ("change-abandon", "放弃计划变更", "POST", "/change-abandon") })
        {
            var route = Route(item.Item3, "/projects/{projectId}/plan" + item.Item4);
            Add("project.plan." + item.Item1, item.Item2, "项目计划", PermissionCodes.ProjectPlanEdit, false,
                item.Item1 == "update" ? [route, Route("PUT", "/projects/{projectId}/plan/holidays")] : [route]);
        }
        // 批量排期路由的项目号指向用于比较的主项目，服务逐个校验目标子项目的编辑权限。
        Add("project.plan.view", "查看项目计划", "项目计划", PermissionCodes.ProjectContentView, true,
            Route("GET", "/projects/{projectId}/plan"), Route("GET", "/projects/{projectId}/plan/portfolio"), Route("GET", "/projects/{projectId}/plan/versions"),
            Route("POST", "/projects/{projectId}/plan/child-schedules/preview"), Route("PUT", "/projects/{projectId}/plan/child-schedules"));
        Add("project.file.view", "查看项目文件", "项目文件", PermissionCodes.ProjectContentView, true,
            Route("GET", "/projects/{projectId}/files"), Route("GET", "/projects/{projectId}/files/{fileId}/preview"));
        result.Add(new(PermissionCodes.ElectricalDrawingUpload, "上传电气图纸", "项目文件",
            "在获准的主项目电气图纸目录上传文件。还须拥有该目录的查看及上传权限。", Sensitive: true)
        {
            Scope = "project", Action = "create", ProjectAuthorization = "role",
            Dependencies = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("files"), "project.file.view"],
            Routes = [Route("POST", "/projects/{projectId}/folders/{folderId}/electrical-drawing-uploads")]
        });
        foreach (var item in new[] { ("create", "新建项目文件夹", "POST", "/folders/{folderId}/children"), ("edit", "编辑项目文件夹", "PATCH", "/folders/{folderId}"), ("move", "移动项目文件夹", "POST", "/folders/{folderId}/move"), ("delete", "删除项目文件夹", "DELETE", "/folders/{folderId}"), ("upload", "上传项目文件", "POST", "/folders/{folderId}/file-uploads"), ("download", "下载项目文件", "GET", "/files/{fileId}/content"), ("rename", "重命名项目文件", "PATCH", "/files/{fileId}"), ("description", "编辑项目文件说明", "PUT", "/files/{fileId}/description"), ("relocate", "移动项目文件", "POST", "/files/{fileId}/move"), ("recycle", "回收项目文件", "DELETE", "/files/{fileId}"), ("restore", "恢复项目文件", "POST", "/files/{fileId}/restore") })
            Add("project.file." + item.Item1, item.Item2, "项目文件", PermissionCodes.ProjectContentView, true, Route(item.Item3, "/projects/{projectId}" + item.Item4));
        foreach (var item in new[] { ("view", "查看OPL", "GET", ""), ("create", "创建OPL问题", "POST", ""), ("edit", "编辑OPL问题", "PUT", "/{issueId}"), ("complete", "完成OPL问题", "POST", "/{issueId}/complete"), ("download", "下载OPL附件", "GET", "/{issueId}/attachments/{attachmentId}") })
        {
            var path = "/projects/{projectId}/opl" + item.Item4;
            var route = Route(item.Item3, path);
            Add("project.opl." + item.Item1, item.Item2, "项目OPL", PermissionCodes.ProjectContentView, true,
                item.Item1 switch
                {
                    "create" => [route, Route("POST", path + "/speech/transcribe"), Route("POST", path + "/import/preview"), Route("POST", path + "/import/{previewId}/commit")],
                    "edit" => [route, Route("POST", path + "/speech/transcribe")],
                    _ => [route]
                });
        }
        foreach (var item in new[] { ("register", "登记图档", "POST", "/projects/{projectId}/documents/register"), ("checkout", "签出图档", "POST", "/documents/{documentId}/checkout"), ("archive", "存档图档", "POST", "/documents/{documentId}/checkin"), ("restore", "恢复图档历史版本", "POST", "/documents/{documentId}/versions/{versionId}/restore") })
            Add("document." + item.Item1, item.Item2, "项目图档", PermissionCodes.DocumentEdit, true, Route(item.Item3, item.Item4));
        Add("document.view", "查看图档及版本", "项目图档", PermissionCodes.ProjectContentView, true,
            Route("GET", "/projects/{projectId}/documents"), Route("GET", "/documents/{documentId}/versions"),
            Route("POST", "/documents/version-verifications") with { ReadOnlyPost = true });
        foreach (var item in new[] { ("create", "创建发布包", "POST", "/release-packages"), ("edit", "编辑发布包草稿", "PUT", "/release-packages/{releasePackageId}/draft"), ("delete", "删除发布包草稿", "DELETE", "/release-packages/{releasePackageId}/draft"), ("submit", "提交发布包", "POST", "/release-packages/{releasePackageId}/submit"), ("withdraw", "撤回发布包", "POST", "/release-packages/{releasePackageId}/withdraw") })
            Add("release." + item.Item1, item.Item2, "审批发布", PermissionCodes.ReleaseManage, false, Route(item.Item3, item.Item4));
        Add("release.view", "查看发布记录", "审批发布", PermissionCodes.ProjectContentView, true, Route("GET", "/projects/{projectId}/release-packages"),
            Route("GET", "/projects/{projectId}/bom-finalizations"),
            Route("GET", "/projects/{projectId}/release-packages/change-overview"),
            Route("GET", "/release-packages/{releasePackageId}/drawing-review/{documentId}/preview"),
            Route("POST", "/release-packages/{releasePackageId}/drawing-review/{documentId}/preview") with { ReadOnlyPost = true });
        foreach (var category in new[] { ("mechanical", "标准件／非标件BOM", PermissionCodes.BomMechanicalEdit), ("electrical", "电气件BOM", PermissionCodes.BomElectricalEdit) })
        {
            foreach (var action in new[] { ("create", "新增明细"), ("update", "编辑明细"), ("delete", "删除明细"), ("restore", "恢复明细"), ("import", "导入明细") })
                Add($"bom.{category.Item1}.row.{action.Item1}", action.Item2, category.Item2, category.Item3, false);
            var kinds = category.Item1 == "electrical" ? new[] { "electrical" } : new[] { "standard", "nonstandard" };
            Add($"bom.{category.Item1}.row.view", "查看明细", category.Item2, PermissionCodes.ProjectContentView, true, kinds.Select(kind => Route("GET", $"/projects/{{projectId}}/boms/{kind}")).ToArray());
            Add($"bom.{category.Item1}.row.export", "导出明细", category.Item2, PermissionCodes.ProjectContentView, true, kinds.Select(kind => Route("GET", $"/projects/{{projectId}}/boms/{kind}/export")).ToArray());
            var import = result.FindIndex(item => item.Code == $"bom.{category.Item1}.row.import");
            result[import] = result[import] with { Routes = kinds.Select(kind => Route("POST", $"/projects/{{projectId}}/boms/{kind}/import")).ToArray(), Dependencies = [PermissionCodes.ProjectContentView, $"bom.{category.Item1}.row.create", $"bom.{category.Item1}.row.update", $"bom.{category.Item1}.row.delete"] };
        }
        foreach (var operation in result.Where(item => item.Scope == "project" && (item.LegacyPermission is not null || item.Routes.Count > 0) && item.Action != "view").ToArray())
        {
            var view = result.FirstOrDefault(item => item.Module == operation.Module && item.Code.EndsWith(".view"));
            if (view is not null) result[result.IndexOf(operation)] = operation with { Dependencies = operation.Dependencies.Append(view.Code).Distinct().ToArray() };
        }
        // 主项目认领只依赖项目查看和写入，不需要读取历史项目岗位目录。
        result.Add(new(PermissionCodes.ProjectManagerClaim, "认领主项目（仅本人）", "项目分工",
            "仅可将本人设为本公司已分配执行事业部且项目经理空缺的主项目经理。不能代他人认领或更换现任经理。", Sensitive: true)
        {
            Scope = "project", Action = "edit", Dependencies = [PermissionCodes.ProjectView, ProjectCenterPermissions.Write],
            Routes = [new("POST", "/api/projects/{projectId:guid}/staffing/claim") { ProjectAuthorizedByHandler = true }]
        });
        // 生产状态独立授权，不能添加到现有生产操作的通用前置权限。
        result.Add(new(PermissionCodes.ProductionStatusView, "查看生产状态", "生产跟踪", "在授权项目中查看发布包、批次和生产进度。", Sensitive: true)
        {
            Scope = "project", Action = "view", ProjectAuthorization = "role",
            Dependencies = [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView]
        });
        result.Add(new(PermissionCodes.MaterialCodeApprove, "审批料号申请", "料品管理",
            "在获授权项目中，批准或退回当前分配给本人的料号申请。", Sensitive: true)
        {
            Scope = "project", Action = "edit", ProjectAuthorization = "role",
            Dependencies = [PermissionCodes.ProjectContentView, PermissionCodes.MaterialView]
        });
        result.Add(new(PermissionCodes.ProjectProcurementReturnEdit, "登记采购退货处理结果", "项目备料",
            "在授权项目的备料页核实并登记采购退货数量、退款或补发情况。", Sensitive: true)
        {
            Scope = "project", Action = "edit", ProjectAuthorization = "role",
            Dependencies = [PermissionCodes.ProjectContentView, ProjectCenterPermissions.Tab("procurement"), ProjectCenterPermissions.Write],
            Routes = [Route("PUT", "/projects/{projectId}/procurement-tracking/returns")]
        });
        result.Add(new("release.finalize", "设为设备定版", "审批发布",
            "在授权项目中选定已正式发布的 BOM 版本作为复制设备的依据，保留历次定版。", Sensitive: true)
        {
            Scope = "project", Action = "edit", ProjectAuthorization = "role",
            Dependencies = ["release.view", ProjectCenterPermissions.Tab("release"), ProjectCenterPermissions.Write],
            Routes = [Route("POST", "/projects/{projectId}/bom-finalizations")]
        });
        result.Add(new("release.outside.create", "发起计划外购买", "审批发布",
            "在授权项目中新增、维护、提交、撤回和删除本人计划外购买申请。按明细另校验对应 BOM 查看权限。", Sensitive: true)
        {
            Scope = "project", Action = "edit", ProjectAuthorization = "role",
            Dependencies = ["release.view", ProjectCenterPermissions.Tab("release"), ProjectCenterPermissions.Write],
            Routes = [Route("POST", "/projects/{projectId}/planned-outside-purchases"),
                Route("PUT", "/projects/{projectId}/planned-outside-purchases/{packageId}")]
        });
        result.Add(new(PermissionCodes.ReleaseNodeApprove, "审批发布节点及确认图纸", "审批发布",
            "处理当前分配给本人的发布审批节点。逐图确认和登记问题还须能查看该项目图档页签。", Sensitive: true)
        {
            Scope = "project", Action = "edit", ProjectAuthorization = "role",
            Dependencies = ["release.view", ProjectCenterPermissions.Tab("release"), ProjectCenterPermissions.Write],
            Routes = [
                Route("POST", "/release-packages/{releasePackageId}/drawing-review"),
                Route("POST", "/release-packages/{releasePackageId}/drawing-review/node"),
                Route("POST", "/approval-tasks/{taskId}/decision"),
                Route("POST", "/approval-tasks/{taskId}/transfer"),
                Route("GET", "/approval-tasks/{taskId}/transfer-candidates")
            ]
        });
        var releaseViewIndex = result.FindIndex(p=>p.Code=="release.view");
        result[releaseViewIndex] = result[releaseViewIndex] with { Routes=result[releaseViewIndex].Routes.Append(Route("GET","/projects/{projectId}/release-drawing-reviews")).ToArray() };
        var emergencyIndex = result.FindIndex(p => p.Code == PermissionCodes.ApprovalEmergencySubstitute);
        result[emergencyIndex] = result[emergencyIndex] with
        {
            Routes = [
                .. result[emergencyIndex].Routes,
                Route("POST", "/release-packages/{releasePackageId}/drawing-review/emergency"),
                Route("POST", "/release-packages/{releasePackageId}/drawing-review/node/emergency")
            ]
        };
        result.AddRange(ProjectFileFormPermissions.Definitions());
        result.AddRange(SparePartPermissions.Definitions());
        result.AddRange(PurchaseCostPermissions.Definitions());
        result.AddRange(PurchaseAnalysisPermissions.Definitions());
        result.AddRange(AiPermissions.Definitions());
        result.AddRange(ProductionCenterPermissions.Definitions());
        result.AddRange(WorkshopPermissions.Definitions());
        result.AddRange(ElectricalReleasePermissions.Definitions());
        result.AddRange(ElectricalApprovalPermissions.Definitions());
        result.AddRange(ElectricalDrawingReleasePermissions.Definitions());
        result.AddRange(ProductionMobilePermissions.Definitions());
        result.Add(DesignToolsPermissions.Definition);
        result.AddRange(QualityReviewPermissions.Definitions());
        result.AddRange(ProcessInspectionPermissions.Definitions());
        result.Add(new(SchemaMarker, "权限配置格式", "系统内部") { Hidden = true });
        var bundles = result.Where(item => item.LegacyPermission is not null && item.LegacyPermission != PermissionCodes.ProjectContentView).Select(item => item.LegacyPermission!).ToHashSet();
        var keys = result.Select(item => item.Code).ToHashSet(StringComparer.Ordinal);
        if (keys.Count != result.Count || result.SelectMany(item => item.Dependencies).Any(code => !keys.Contains(code))) throw new InvalidOperationException("功能目录存在重复权限或缺失的依赖，请检查功能声明。");
        return result.Select(item => bundles.Contains(item.Code) ? item with { Hidden = true } : item).ToArray();
    }

    private static PermissionDefinition Describe(PermissionDefinition item)
    {
        // 立项申请先于项目存在，按当前公司授权。项目清单仍是入口前置，立项预算单独授权。
        if (item.Code == PermissionCodes.ProjectApplicationBudgetAdd)
            return item with
            {
                Scope = "company", Action = "edit",
                Dependencies = [PermissionCodes.ProjectView, PermissionCodes.ProjectApplicationBudgetView],
                Routes = [new("POST", "/api/project-applications/{id}/budget-additions")]
            };
        if (item.Code is PermissionCodes.ProjectApplicationPresalesConfirm or PermissionCodes.ProjectApplicationPresalesMaintain or PermissionCodes.ProductCategoryManage)
            return item with { Action = Action(item.Code, item.Name) };
        if (item.Code is PermissionCodes.ProjectApplicationSubmit or PermissionCodes.ProjectApplicationApprove)
            return item with { Dependencies = [PermissionCodes.ProjectView], Action = Action(item.Code, item.Name) };
        var project = !PermissionCodes.IsProjectApplicationBudget(item.Code) &&
            (item.Code.StartsWith("validation-plan.") || item.Code.StartsWith("project.") || item.Code.StartsWith("quality.") || item.Code.StartsWith("document.") || item.Code.StartsWith("bom.") || item.Code.StartsWith("drawing-review.") || item.Code.StartsWith("release.") || item.Code.StartsWith("approval.") || item.Code.StartsWith("production.drawing."));
        var dependencies = new List<string>();
        if (item.Code == PermissionCodes.ProjectApplicationBudgetEdit) dependencies.Add(PermissionCodes.ProjectApplicationBudgetView);
        if (project && item.Code != PermissionCodes.ProjectView) dependencies.Add(PermissionCodes.ProjectView);
        if (project && item.Code != PermissionCodes.ProjectContentView && (item.Module is "项目内容" or "质量资料" or "图纸审核" or "审批发布" || item.Code == PermissionCodes.ProjectBudgetView)) dependencies.Add(PermissionCodes.ProjectContentView);
        if (item.Code is PermissionCodes.ProjectContentReset or PermissionCodes.ProjectChildManagerAssign or PermissionCodes.ProjectCustomPositionAssign or PermissionCodes.ProjectDesignerAssign)
            dependencies.Add(ProjectCenterPermissions.Write);
        if (item.Code == PermissionCodes.ProjectCustomPositionAssign) dependencies.Add(ProjectCenterPermissions.Tab("information"));
        if (item.Code.StartsWith("project.budget.") && item.Code != PermissionCodes.ProjectBudgetView) dependencies.Add(PermissionCodes.ProjectBudgetView);
        if (item.Code is PermissionCodes.ProjectBudgetExecutionEdit or PermissionCodes.ProjectMaterialBudgetAmountEdit
            or PermissionCodes.ProjectMaterialActualAmountEdit or PermissionCodes.ProjectLaborBudgetAmountEdit
            or PermissionCodes.ProjectLaborActualAmountEdit)
            dependencies.AddRange([ProjectCenterPermissions.Tab("budget"), ProjectCenterPermissions.Write]);
        if (item.Code is PermissionCodes.ProjectBudgetEdit or PermissionCodes.ProjectMaterialBudgetAmountEdit or PermissionCodes.ProjectLaborBudgetAmountEdit)
            dependencies.Add(PermissionCodes.ProjectBudgetExecutionEdit);
        if (item.Code == PermissionCodes.ProjectBudgetAssessmentEdit)
            dependencies.Add(AuthorizationActions.FinancialBudgetMaintain);
        if (item.Code == PermissionCodes.ProjectBudgetActualEdit)
            dependencies.Add(AuthorizationActions.FinancialActualMaintain);
        if (item.Code is PermissionCodes.ProjectBudgetAssessmentEdit or PermissionCodes.ProjectBudgetPurchaseCorrectionEdit)
            dependencies.AddRange([AuthorizationActions.FinancialBudgetRead, ProjectCenterPermissions.Tab("budget"), ProjectCenterPermissions.Write]);
        if (item.Code == PermissionCodes.ProjectBudgetAdjustmentReceive)
            dependencies.AddRange([PermissionCodes.ProjectOriginalBudgetView, PermissionCodes.ProjectBudgetExecutionEdit]);
        if (item.Code == PermissionCodes.ProjectOriginalBudgetView)
            dependencies.Add(ProjectCenterPermissions.Tab("budget"));
        if (item.Code == PermissionCodes.ValidationPlanExport)
            dependencies.AddRange([ProjectCenterPermissions.Tab("validation-plan"), ProjectCenterPermissions.Export]);
        if (item.Code == PermissionCodes.ProjectBudgetSettlementEdit) dependencies.Add(PermissionCodes.ProjectBudgetSettlementView);
        if (item.Code.StartsWith("program-template.") && item.Code != PermissionCodes.ProgramTemplateView) dependencies.Add(PermissionCodes.ProgramTemplateView);
        if (item.Code == PermissionCodes.StandardLibraryManage) dependencies.Add(PermissionCodes.StandardLibraryView);
        if (item.Code == PermissionCodes.ProductionSupplierManage) dependencies.Add(PermissionCodes.ProductionSupplierView);
        if (item.Code is PermissionCodes.MaterialRelationManage or PermissionCodes.MaterialRelationPublish) dependencies.Add(PermissionCodes.MaterialRelationView);
        if (item.Code == PermissionCodes.MaterialManage) dependencies.Add(PermissionCodes.MaterialApply);
        if (item.Code == PermissionCodes.MaterialApply) dependencies.Add(PermissionCodes.MaterialView);
        if (item.Code == PermissionCodes.MaterialNotify) dependencies.Add(PermissionCodes.MaterialView);
        if (item.Code == PermissionCodes.RoleSettingsEdit) dependencies.Add(PermissionCodes.RoleSettingsView);
        if (item.Code == PermissionCodes.ProjectPermissionSettingsEdit) dependencies.Add(PermissionCodes.ProjectPermissionSettingsView);
        var position = item.Code is PermissionCodes.ProjectPlanEdit or PermissionCodes.ProjectEdit or PermissionCodes.ProjectDelete or PermissionCodes.ProjectChildCreate or PermissionCodes.ProjectDesignerAssign or PermissionCodes.BomEdit or PermissionCodes.BomMechanicalEdit or PermissionCodes.BomElectricalEdit or PermissionCodes.ValidationPlanEdit or PermissionCodes.ReleaseManage;
        return item with { Scope = project ? "project" : item.Scope, Action = item.Action == "other" ? Action(item.Code, item.Name) : item.Action, Dependencies = dependencies, ProjectAuthorization = item.Code == PermissionCodes.ProjectBudgetView ? "budget" : position ? "position" : "role" };
    }

    public static string Action(string code, string name) => code.EndsWith(".notify", StringComparison.Ordinal) ? "notify"
        : Regex.IsMatch(code, @"\.(view|download)$") || Regex.IsMatch(name, "查看|浏览|下载|查询") ? "view"
        : Regex.IsMatch(code, @"\.(delete|recycle)$") || Regex.IsMatch(name, "删除|回收|作废") ? "delete"
        : Regex.IsMatch(code, @"\.(create|register|upload)$") || Regex.IsMatch(name, "新建|创建|登记|上传") ? "create"
        : Regex.IsMatch(code, @"\.(edit|update|rename|description)$") || Regex.IsMatch(name, "编辑|维护|配置") ? "edit" : "other";

    public static IReadOnlySet<string> Expand(IEnumerable<string> source)
    {
        var values = source.ToHashSet(StringComparer.Ordinal);
        foreach (var operation in RolePermissionCatalog.Permissions.Where(item => item.LegacyPermission is not null))
            if (values.Contains(operation.LegacyPermission!) && (operation.LegacyPermission != PermissionCodes.ProjectContentView || !values.Contains(SchemaMarker))) values.Add(operation.Code);
        ProjectCenterPermissions.ExpandLegacy(values);
        return values;
    }

    public static bool Contains(IReadOnlySet<string> permissions, string code) => permissions.Contains(code)
        || RolePermissionCatalog.Permissions.Any(item => item.LegacyPermission == code && permissions.Contains(item.Code));

    public static IReadOnlySet<string> Effective(IEnumerable<string> source)
    {
        var values = Expand(source).ToHashSet(StringComparer.Ordinal);
        foreach (var item in RolePermissionCatalog.Permissions.Where(item => item.LegacyPermission is not null))
            if (values.Contains(item.Code)) values.Add(item.LegacyPermission!);
        values.Remove(SchemaMarker);
        values.Remove(ProjectCenterPermissions.SchemaMarker);
        return values;
    }
}
