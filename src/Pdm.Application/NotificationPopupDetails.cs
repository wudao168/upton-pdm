using System.Globalization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record NotificationPopupField(string Label, string Value);

public sealed record NotificationPopupDetails(Guid NotificationId, string Title, bool Important, string? Emphasis,
    string? Requirement, IReadOnlyList<NotificationPopupField> Fields, string ViewLabel)
{
    public static IReadOnlyList<NotificationPopupDetails> ForInbox(IReadOnlyList<UserNotification> notifications,
        IReadOnlyDictionary<Guid, string> projectCodes, IReadOnlyDictionary<Guid, string> returnComments) =>
        // The inbox lists the newest first. Preserve arrival order within each priority.
        notifications.Reverse()
            .Select(notice => Create(notice, notice.ProjectId is Guid projectId ? projectCodes.GetValueOrDefault(projectId) : null,
                returnComments.GetValueOrDefault(notice.Id)))
            .OrderByDescending(details => details.Important)
            .ToArray();

    private static NotificationPopupDetails Create(UserNotification notice, string? projectCode, string? returnComment)
    {
        var content = notice.Content.Trim();
        var type = NotificationReminderRules.PopupType(notice.Category);
        return notice.Category switch
        {
            UnreleasedMaterials.Category => CreateDetails(notice, "立即处理", notice.WorkKind == "exception", null, content, []),
            "EditLockHandoff" => Handoff(notice, content, projectCode),
            "ReleaseApprovalPending" => ReleaseApproval(notice, content),
            ReleaseDrawingReworkNotifications.ResubmittedCategory => DrawingRelease(notice, content, returnComment, resubmitted: true),
            ReleaseDrawingReworkNotifications.Category => DrawingRelease(notice, content, returnComment, resubmitted: false),
            "ReleaseApprovalRejected" => Rejected(notice, content, drawingReview: false),
            "DrawingReviewChangesRequested" => Rejected(notice, content, drawingReview: true),
            _ when NotificationReminderRules.IsReleasePublication(notice) => CreateDetails(notice, "查看发布单", false, null,
                "请核对本次 BOM 发布内容及后续采购、制造安排。", ReleaseFields(Before(content, " 已发布") ?? content, "发布单")),
            _ => CreateDetails(notice, type switch
            {
                "project-todo" or "project-work" => "查看待办",
                "opl-response-popup" => "查看问题",
                "edit-request-popup" or "drawing-review" => "查看图档",
                "stock-low" => "查看库存",
                "work-hours" => "查看工时",
                "system" when notice.SourceKey.StartsWith("preview-host:", StringComparison.Ordinal) => "查看图纸转换",
                _ => "查看详情"
            }, false, null, null, [])
        };
    }

    private static NotificationPopupDetails ReleaseApproval(UserNotification notice, string content)
    {
        var subject = Before(content, " 待您审批");
        var fields = ReleaseFields(subject, "发布单");
        return CreateDetails(notice, "查看发布单", false, null, fields.Count == 0 ? null : "审批发布单", fields);
    }

    private static NotificationPopupDetails Handoff(UserNotification notice, string content, string? projectCode)
    {
        const string filePrefix = "已将";
        const string beforeMinutes = "存档并交接给您，请在";
        const string afterMinutes = "分钟内从PLM获取最新版本并编辑。";
        var start = content.IndexOf(filePrefix, StringComparison.Ordinal);
        var boundary = content.LastIndexOf(beforeMinutes, StringComparison.Ordinal);
        var fields = new List<NotificationPopupField>();
        string? emphasis = null;
        string? requirement = null;
        if (start >= 0 && boundary > start + filePrefix.Length && content.EndsWith(afterMinutes, StringComparison.Ordinal))
        {
            Add(fields, "图档", content[(start + filePrefix.Length)..boundary]);
            var minuteTextStart = boundary + beforeMinutes.Length;
            var minuteTextEnd = content.Length - afterMinutes.Length;
            if (minuteTextEnd > minuteTextStart && int.TryParse(content.AsSpan(minuteTextStart, minuteTextEnd - minuteTextStart),
                    NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes > 0)
            {
                emphasis = $"{minutes} 分钟内";
                requirement = "获取最新版本并编辑";
            }
        }
        Add(fields, "项目", projectCode);
        return CreateDetails(notice, "查看图档", true, emphasis, requirement, fields) with { Title = "图档交接" };
    }

    private static NotificationPopupDetails DrawingRelease(UserNotification notice, string content, string? returnComment, bool resubmitted)
    {
        var subject = Before(content, resubmitted ? "。请在图档页审核新版。" : "。点击查看审核意见");
        var fields = ReleaseFields(subject, "发布单").ToList();
        if (subject?.Split(" · ", 3, StringSplitOptions.TrimEntries) is [_, _, var document])
        {
            // Only the resubmission template appends a version after the file name.
            var versionSeparator = resubmitted ? document.LastIndexOf(" · ", StringComparison.Ordinal) : -1;
            Add(fields, "图档", versionSeparator > 0 ? document[..versionSeparator] : document);
            if (versionSeparator > 0) Add(fields, "版本", document[(versionSeparator + 3)..]);
        }

        if (resubmitted)
            return CreateDetails(notice, "查看图档", false, null, fields.Count == 0 ? null : "审核新版图档", fields);

        var requirement = string.IsNullOrWhiteSpace(returnComment) ? null : returnComment.Trim();
        if (requirement is null && fields.Count > 0) requirement = "查看审核意见后修改图纸";
        return CreateDetails(notice, "查看图档", true, "修改后存档", requirement, fields);
    }

    private static NotificationPopupDetails Rejected(UserNotification notice, string content, bool drawingReview)
    {
        const string reasonMarker = "退回：";
        var reasonAt = content.IndexOf(reasonMarker, StringComparison.Ordinal);
        var reason = reasonAt < 0 ? null : content[(reasonAt + reasonMarker.Length)..].Trim();
        var subject = reasonAt < 0 ? null : Before(content[..reasonAt], " 被");
        var drawingNumber = subject is null ? -1 : subject.IndexOf(" 的 ", StringComparison.Ordinal);
        var fields = ReleaseFields(drawingNumber >= 0 ? subject![..drawingNumber] : subject,
            drawingReview ? "审核单" : "发布单").ToList();
        if (drawingNumber >= 0) Add(fields, "图号", subject![(drawingNumber + 3)..]);

        return CreateDetails(notice, drawingReview ? "查看审核" : "查看发布单", true, "整改后重新提交",
            reason is { Length: 0 } ? "查看退回意见" : reason, fields);
    }

    private static NotificationPopupDetails CreateDetails(UserNotification notice, string viewLabel, bool important, string? emphasis,
        string? requirement, IReadOnlyList<NotificationPopupField> fields) =>
        new(notice.Id, notice.Title, important, emphasis, requirement, fields, viewLabel);

    private static IReadOnlyList<NotificationPopupField> ReleaseFields(string? subject, string packageLabel)
    {
        if (subject?.Split(" · ", 3, StringSplitOptions.TrimEntries) is not { Length: >= 2 } parts
            || parts[0].Length == 0 || parts[1].Length == 0) return [];
        return [new("项目", parts[0]), new(packageLabel, parts[1])];
    }

    private static string? Before(string value, string marker)
    {
        var index = value.IndexOf(marker, StringComparison.Ordinal);
        return index > 0 ? value[..index] : null;
    }

    private static void Add(List<NotificationPopupField> fields, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) fields.Add(new(label, value.Trim()));
    }
}
