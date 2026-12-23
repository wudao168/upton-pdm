using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record StockAlertGroup(DateOnly Day, DateTimeOffset LatestAt, int MaterialCount, int UnreadCount);
public sealed record StockAlertReadRequest(DateTimeOffset Through, string? MaterialKey = null);

public static class StockAlertNotifications
{
    public const string Category = "stocked-material";
    public const string MaterialSeparator = " · ";
    public const string SourcePrefix = "stocked-low:";
    public const int BusinessUtcOffsetHours = 8;
    private static readonly TimeSpan BusinessUtcOffset = TimeSpan.FromHours(BusinessUtcOffsetHours);

    public static string CompanyPrefix(Guid companyId) => $"{SourcePrefix}{companyId:N}:";
    public static bool IsStockAlert(UserNotification notice) => notice.Category == Category && notice.SourceKey.StartsWith(SourcePrefix, StringComparison.Ordinal);
    public static DateOnly Day(DateTimeOffset time) => DateOnly.FromDateTime(time.ToOffset(BusinessUtcOffset).DateTime);
    public static DateTimeOffset Start(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), BusinessUtcOffset);

    public static string MaterialKey(UserNotification notification)
    {
        var separator = notification.Content.IndexOf(MaterialSeparator, StringComparison.Ordinal);
        var code = separator > 0 ? notification.Content[..separator].Trim() : "";
        return code.Length > 0 ? code : notification.SourceKey;
    }

    public static StockAlertGroup Summarize(DateOnly day, IReadOnlyList<UserNotification> notifications) => new(day,
        notifications.Max(n => n.CreatedAt), notifications.Select(MaterialKey).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
        notifications.Where(n => n.ReadAt is null).Select(MaterialKey).Distinct(StringComparer.OrdinalIgnoreCase).Count());
}
