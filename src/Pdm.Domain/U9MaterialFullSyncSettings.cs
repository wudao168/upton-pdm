namespace Upton.Pdm.Domain;

public sealed record U9MaterialFullSyncSettings(
    bool AutoSyncEnabled,
    TimeOnly ScheduleTime,
    int SyncIntervalHours,
    int ReferencePageSize,
    int DetailBatchSize,
    IReadOnlyList<string>? CategoryCodes = null)
{
    public const int MaximumReferencePageSize = 1000;
    public const int MaximumDetailBatchSize = 50;
    public const int RetryIntervalMinutes = 30;
    public static U9MaterialFullSyncSettings Default { get; } =
        new(true, new TimeOnly(2, 0), 24, MaximumReferencePageSize, MaximumDetailBatchSize);

    public static bool IsSelectable(MaterialCategory category) =>
        category.IsVisible && category.IsActive && category.PdmKind is not null;

    // 旧设置没有独立范围。首次编辑分类前按原规则固定范围，显式空集合始终表示不选任何分类。
    public static string[] LegacyCategoryCodes(IEnumerable<MaterialCategory> categories) =>
        categories.Where(category => category.AllowCreate && IsSelectable(category))
            .OrderBy(category => category.SortOrder)
            .ThenBy(category => category.Code, StringComparer.OrdinalIgnoreCase)
            .Select(category => category.Code)
            .ToArray();

    public DateTimeOffset? NextRunAt(U9MaterialFullSyncRun? latest, DateTimeOffset utcNow)
    {
        if (!AutoSyncEnabled || CategoryCodes is { Count: 0 }) return null;

        var now = utcNow.ToOffset(TimeSpan.FromHours(8));
        var first = new DateTimeOffset(now.Date.Add(ScheduleTime.ToTimeSpan()), now.Offset);
        var start = now < first ? first.AddDays(-1) : first;
        var interval = TimeSpan.FromHours(SyncIntervalHours);
        var slot = start.AddTicks((now - start).Ticks / interval.Ticks * interval.Ticks);
        if (slot.Date < now.Date) return slot + interval;

        if (latest is null) return slot;
        if (latest.Status == U9MaterialFullSyncStatus.Running && latest.StartedAt.AddHours(3) > now)
            return latest.StartedAt.AddHours(3);
        if (latest.Status == U9MaterialFullSyncStatus.Succeeded)
            return latest.StartedAt < slot ? slot : slot + interval;

        var retry = (latest.CompletedAt ?? latest.StartedAt).AddMinutes(RetryIntervalMinutes);
        return retry > slot ? retry : slot;
    }
}
