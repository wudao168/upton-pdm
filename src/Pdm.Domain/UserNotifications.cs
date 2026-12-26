namespace Upton.Pdm.Domain;

public sealed record UserNotification(
    Guid Id,
    string Recipient,
    string Category,
    string Title,
    string Content,
    Guid? ProjectId,
    Guid? ReleasePackageId,
    string SourceKey,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReadAt,
    DateOnly? DueDate = null,
    DateTimeOffset? ResolvedAt = null,
    bool IsSenderReceipt = false)
{
    // 仅用于本次收件箱展示。业务办理状态由实际单据或接收人完成记录决定。
    public string? WorkKind { get; init; }
    public int? WorkCount { get; init; }
    // 变更和审批另有来源前缀，不能按消息类别整体过滤。
    public bool IsPlanDeadlineReminder => Category == "project-plan"
        && (SourceKey.StartsWith("project-plan:", StringComparison.OrdinalIgnoreCase)
            || SourceKey.Contains(":overdue:", StringComparison.OrdinalIgnoreCase));
}
