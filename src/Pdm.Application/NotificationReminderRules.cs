using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record NotificationReminderRule(bool Enabled, IReadOnlyList<string> MessageTypes)
{
    public IReadOnlyDictionary<string, DateTimeOffset>? EnabledSince { get; init; }
}
public sealed record NotificationReminderPreference(long RowVersion = 0, NotificationReminderRule? Rule = null);
public sealed record NotificationReminderType(string Code, string Name, string Group,
    string Trigger, string Recipients, string Delivery, bool CanPopup);
public sealed record NotificationReminderSettings(Guid CompanyId, IReadOnlyList<NotificationReminderType> MessageTypes,
    NotificationReminderPreference Company, NotificationReminderPreference Personal);
public sealed record NotificationInboxWithPopups(IReadOnlyList<UserNotification> Notifications, IReadOnlyList<Guid> PopupNotificationIds,
    IReadOnlyList<NotificationPopupDetails>? PopupDetails = null)
{
    public IReadOnlyList<PlanTodoGroup>? PlanTodos { get; init; }
    public IReadOnlyList<StockAlertGroup>? StockAlertGroups { get; init; }
    public IReadOnlyList<UserNotification>? ActivePopupNotifications { get; init; }
}

public sealed record NotificationPopupQuery(Guid CompanyId, Guid UserId, DateTimeOffset StartedAt,
    IReadOnlyCollection<Guid> OpenIds, IReadOnlyCollection<string> Categories);

public static class NotificationReminderRules
{
    public const string PopupChannel = "InAppPopup";
    public const string BomPublication = "bom-published";
    public const string PreviewHostAlertPrefix = "preview-host:";
    private static readonly HashSet<string> LegacyCodes = new(StringComparer.Ordinal)
        { "release-approval", "opl-response", "edit-request", "workflow-copy", "other" };
    private static readonly HashSet<string> ExistingPopupCodes = new(StringComparer.Ordinal)
        { BomPublication, "drawing-rework", "edit-handoff", "project-todo", "bom-unreleased", "system" };

    private sealed record Entry(NotificationReminderType Type, string[] Categories);

    private static Entry Item(string code, string name, string group, string trigger, string recipients,
        string delivery, params string[] categories) =>
        new(new(code, name, group, trigger, recipients, delivery, categories.Length > 0), categories);

    private static readonly Entry[] Entries =
    [
        Item("project-todo", "计划变更", "项目与计划", "主计划或副计划基线生效、排期变更", "计划负责人及相关任务责任人", "站内消息", "project-plan"),
        Item("project-deadline", "计划到期与逾期", "项目与计划", "按当前生效基线和工作日生成", "任务负责人", "我的待办"),
        Item("project-work", "项目与个人待办", "项目与计划", "分派事项、短期目标或日历待办", "被分派人", "我的待办", "ProjectTodo"),
        Item("project-assignment", "项目分配与分工", "项目与计划", "分配项目或待补项目负责人", "项目成员及相关负责人", "我的待办、站内消息", "ProjectAssigned", "ProjectStaffingPending"),
        Item("project-application", "立项、预算与计划审批", "项目与计划", "立项申请、预算追加、计划相关审批及结果", "审批人、申请人或责任人", "我的待办、站内消息"),
        Item("project-activity", "项目动态", "项目与计划", "分工、计划、项目暂停恢复和发布等变化", "有查看权限的相关项目成员", "项目动态"),
        Item("release-review-popup", "发布待审与复审", "BOM 与发布", "BOM、电气图纸、计划外购买等流转至当前节点", "当前审批人", "我的待办", "ReleaseApprovalPending", "ReleaseDrawingResubmitted"),
        Item(BomPublication, "BOM 发布完成", "BOM 与发布", "长交期、正式或增补变更发布完成", "具备发布查看权限的既有接收人", "站内消息", "ReleaseDepartment"),
        Item("release-delivery", "发布交付与异常", "BOM 与发布", "转图、归档、生产资料未齐等结果", "发布人及有权处理的相关人员", "我的待办、站内消息", "ReleasePreviewResult", "ReleaseDeliveryResult", "ReleaseManagementRisk"),
        Item("bom-unreleased", "未发布物料", "BOM 与发布", "达到待办、弹窗或风险工作日档位", "按现有规则通知责任人", "我的待办、项目风险", UnreleasedMaterials.Category),
        Item("drawing-review", "图纸待审与批准", "图档与协作", "图纸分派、重提或进入主管批准节点", "当前审核人", "我的待办", "DrawingReviewAssigned", "DrawingReviewResubmitted", "DrawingReviewSupervisorApproval"),
        Item("drawing-rework", "退回整改", "图档与协作", "发布审批或图纸审核退回", "当前整改责任人", "我的待办", "ReleaseApprovalRejected", "DrawingReviewChangesRequested", ReleaseDrawingReworkNotifications.Category),
        Item("edit-handoff", "图档交接", "图档与协作", "图档存档并交接", "指定接收人", "我的待办", "EditLockHandoff"),
        Item("edit-request-popup", "图档编辑申请与占用提醒", "图档与协作", "申请编辑、占用到期或交接升级", "相应编辑人或处理人", "我的待办", "EditLockRequested", "EditLockOverdue", "EditLockEscalated"),
        Item("material-review", "料品及料号待审与同步处理", "料品与库存", "料品或料号待标准化审核、同步失败待办", "有权审批或处理同步的人员", "我的待办"),
        Item("material-result", "料品及料号退回", "料品与库存", "料品主档或料号申请被退回", "原申请人", "我的待办", "MaterialMasterRejected", "MaterialCodeApplicationRejected"),
        Item("stock-low", "常备件低库存", "料品与库存", "现存量低于安全库存量", "公司配置的获授权人员", "我的待办、站内消息", StockAlertNotifications.Category),
        Item("opl-response-popup", "OPL 待回填", "OPL 与质量", "开口问题分派待回填或处理", "问题责任人", "我的待办", ProjectOplService.AssignmentCategory),
        Item("opl-group", "OPL 钉钉群通知", "OPL 与质量", "问题提交或按业务规则催办", "已绑定的项目群", "钉钉群"),
        Item("quality-action", "质量复盘与改善", "OPL 与质量", "改善审批、执行、验证或共性问题复发", "获授权的审批人及相应责任人", "我的待办", QualityReviewService.NotificationCategory),
        Item("validation-review", "验证计划与质量验收", "OPL 与质量", "提交审批、结果或退回", "审批人及原提交人", "我的待办、站内消息"),
        Item("company-approval", "费用、奖金与程序模板", "公司事务", "审批、评分、分配、发放或发布结果", "审批人、经办人或申请人", "我的待办、站内消息"),
        Item("work-hours", "工时缺填与更正", "公司事务", "缺填或不足、工时由授权人员更正", "应填人员或被更正人员", "工时管理、站内消息", "work-hours", "work-hours-correction"),
        Item("workflow-copy-popup", "流程抄送", "流程抄送", "审批节点通过或业务完成", "按对应流程配置并校验权限", "站内消息", "ApprovalNodeCopy", "ExpenseApprovalCopy", "WorkflowValidationPlan", "WorkflowExpenseCopy", "WorkflowMaterialCode"),
        Item("system", "系统告警", "系统与安全", "系统事件或转图节点持续异常", "有权接收的系统或转图管理人员", "站内消息", "System", "PreviewHostAlert"),
        Item("password-reset", "密码重置申请", "系统与安全", "员工发起重置申请", "获授权的账号管理员", "我的待办")
    ];

    public static IReadOnlyList<NotificationReminderType> Types { get; } = Entries.Select(entry => entry.Type).ToArray();
    private static readonly Dictionary<string, string> PopupTypesByCategory = Entries
        .SelectMany(entry => entry.Categories.Select(category => (Category: category, entry.Type.Code)))
        .ToDictionary(entry => entry.Category, entry => entry.Code, StringComparer.Ordinal);

    public static string[] StoredPopupCategories(NotificationReminderRule rule) =>
        rule.Enabled ? PopupTypesByCategory.Where(entry => rule.MessageTypes.Contains(entry.Value)).Select(entry => entry.Key).ToArray() : [];

    internal static string? PopupType(string category) => PopupTypesByCategory.GetValueOrDefault(category);

    public static NotificationReminderRule DefaultPopup { get; } = new(true, ["release-approval", "drawing-rework", "edit-handoff", "bom-unreleased"]);

    public static NotificationReminderRule Validate(NotificationReminderRule rule)
    {
        if (rule.MessageTypes is null || rule.MessageTypes.Count > Types.Count + LegacyCodes.Count
            || rule.MessageTypes.Any(code => !LegacyCodes.Contains(code) && !Types.Any(type => type.CanPopup && type.Code == code)))
            throw new PdmRuleException("消息类型无效，请重新选择弹窗范围。");

        return rule with { MessageTypes = rule.MessageTypes.Distinct(StringComparer.Ordinal).ToArray() };
    }

    public static NotificationReminderRule ApplyActivationTimes(NotificationReminderRule rule,
        NotificationReminderRule previous, DateTimeOffset now)
    {
        var times = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        if (rule.Enabled)
            foreach (var code in rule.MessageTypes.Where(code => !ExistingPopupCodes.Contains(code) && !LegacyCodes.Contains(code)))
                times[code] = previous.Enabled && previous.MessageTypes.Contains(code)
                    && previous.EnabledSince?.TryGetValue(code, out var started) == true ? started : now;
        return rule with { EnabledSince = times.Count == 0 ? null : times };
    }

    public static IReadOnlyList<UserNotification> PopupNotifications(IReadOnlyList<UserNotification> notifications, NotificationReminderRule rule)
    {
        if (!rule.Enabled || rule.MessageTypes.Count == 0) return [];

        var selected = rule.MessageTypes.ToHashSet(StringComparer.Ordinal);
        return notifications
            .Where(notice => IsPopupCandidate(notice)
                && selected.Contains(PopupTypesByCategory[notice.Category])
                && (rule.EnabledSince?.TryGetValue(PopupTypesByCategory[notice.Category], out var started) != true
                    || notice.CreatedAt >= started))
            .ToArray();
    }

    public static bool IsPopupCandidate(UserNotification notice) =>
        notice.ReadAt is null && notice.ResolvedAt is null && !notice.IsSenderReceipt
        && !notice.IsPlanDeadlineReminder && PopupTypesByCategory.ContainsKey(notice.Category)
        && (notice.Category != "ReleaseDepartment" || IsReleasePublication(notice));

    public static bool IsPreviewHostAlert(UserNotification notice) =>
        notice.SourceKey.StartsWith(PreviewHostAlertPrefix, StringComparison.Ordinal);

    public static bool CanDisplayHostAlert(UserNotification notice, Guid company, bool canManageHost) =>
        !IsPreviewHostAlert(notice)
        || (canManageHost && (notice.SourceKey.StartsWith($"{PreviewHostAlertPrefix}{company:N}:", StringComparison.OrdinalIgnoreCase)
            || notice.SourceKey.StartsWith($"{PreviewHostAlertPrefix}:", StringComparison.Ordinal)));

    public static bool IsReleasePublication(UserNotification notice) =>
        notice.Category == "ReleaseDepartment" && notice.ProjectId.HasValue && notice.ReleasePackageId is Guid releaseId
        && (notice.SourceKey == WorkflowNotificationFlows.ReleaseSourceKey(releaseId, "Published")
            || notice.SourceKey == WorkflowNotificationFlows.ReleaseSourceKey(releaseId, "Changed"));

    public static bool IsBomPublicationScope(ReleaseScope scope) => scope is ReleaseScope.LegacyCombined
        or ReleaseScope.StandardLongLead or ReleaseScope.StandardFormal or ReleaseScope.StandardSupplement
        or ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardLongLead or ReleaseScope.NonStandardSupplement
        or ReleaseScope.ElectricalLongLead or ReleaseScope.ElectricalFormal or ReleaseScope.ElectricalSupplement;

}
