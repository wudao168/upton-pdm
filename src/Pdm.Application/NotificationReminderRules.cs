using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record NotificationReminderRule(bool Enabled, IReadOnlyList<string> MessageTypes);
public sealed record NotificationReminderPreference(long RowVersion = 0, NotificationReminderRule? Rule = null);
public sealed record NotificationReminderType(string Code, string Name);
public sealed record NotificationReminderSettings(Guid CompanyId, IReadOnlyList<NotificationReminderType> MessageTypes,
    NotificationReminderPreference Company, NotificationReminderPreference Personal);
public sealed record NotificationInboxWithPopups(IReadOnlyList<UserNotification> Notifications, IReadOnlyList<Guid> PopupNotificationIds,
    IReadOnlyList<NotificationPopupDetails>? PopupDetails = null)
{
    public IReadOnlyList<PlanTodoGroup>? PlanTodos { get; init; }
    public IReadOnlyList<StockAlertGroup>? StockAlertGroups { get; init; }
    public IReadOnlyList<UserNotification>? ActivePopupNotifications { get; init; }
}

public sealed record NotificationPopupQuery(Guid CompanyId, Guid UserId, DateTimeOffset StartedAt, IReadOnlyCollection<Guid> OpenIds);

public static class NotificationReminderRules
{
    public const string PopupChannel = "InAppPopup";
    public static readonly string[] StoredPopupCategories =
    [
        "EditLockHandoff", "ReleaseApprovalRejected", "DrawingReviewChangesRequested",
        "ReleaseDrawingChangesRequested", "System", "PreviewHostAlert", "project-plan"
    ];

    public static IReadOnlyList<NotificationReminderType> Types { get; } =
    [
        new("release-approval", "发布待审"),
        new("drawing-rework", "退回整改"),
        new("edit-handoff", "图档交接"),
        new("project-todo", "项目待办"),
        new("bom-unreleased", "未发布物料"),
        new("opl-response", "OPL待回填"),
        new("edit-request", "其他编辑权限提醒"),
        new("workflow-copy", "流程抄送"),
        new("system", "系统告警"),
        new("other", "其他业务消息")
    ];

    public static NotificationReminderRule DefaultPopup { get; } = new(true, ["release-approval", "drawing-rework", "edit-handoff", "bom-unreleased"]);

    public static NotificationReminderRule Validate(NotificationReminderRule rule)
    {
        if (rule.MessageTypes is null || rule.MessageTypes.Count > Types.Count
            || rule.MessageTypes.Any(code => Types.All(type => type.Code != code)))
            throw new PdmRuleException("消息类型无效，请重新选择弹窗范围。");

        var selected = rule.MessageTypes.ToHashSet(StringComparer.Ordinal);
        return rule with { MessageTypes = Types.Where(type => selected.Contains(type.Code)).Select(type => type.Code).ToArray() };
    }

    public static IReadOnlyList<UserNotification> PopupNotifications(IReadOnlyList<UserNotification> notifications, NotificationReminderRule rule)
    {
        if (!rule.Enabled || rule.MessageTypes.Count == 0) return [];

        var selected = rule.MessageTypes.ToHashSet(StringComparer.Ordinal);
        return notifications
            .Where(notice => IsPopupCandidate(notice) && selected.Contains(MessageType(notice.Category)))
            .ToArray();
    }

    public static bool IsPopupCandidate(UserNotification notice) =>
        notice.ReadAt is null && notice.ResolvedAt is null && !notice.IsSenderReceipt
        && !notice.IsPlanDeadlineReminder && notice.Category != "work-hours"
        && InboxWork.AllowPopup(notice);

    internal static string MessageType(string category) => category switch
    {
        "ReleaseApprovalPending" or ReleaseDrawingReworkNotifications.ResubmittedCategory => "release-approval",
        "ReleaseApprovalRejected" or "DrawingReviewChangesRequested" or ReleaseDrawingReworkNotifications.Category => "drawing-rework",
        "EditLockHandoff" => "edit-handoff",
        UnreleasedMaterials.Category => "bom-unreleased",
        "ProjectTodo" or "project-plan" or "project-plan-approval" => "project-todo",
        ProjectOplService.AssignmentCategory => "opl-response",
        "ApprovalNodeCopy" or "ExpenseApprovalCopy" => "workflow-copy",
        "System" => "system",
        _ when category.StartsWith("EditLock", StringComparison.Ordinal) => "edit-request",
        _ => "other"
    };
}
