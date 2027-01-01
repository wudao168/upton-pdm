using System.Globalization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProcurementSyncScope(string[] Codes, string Organization, DateOnly? From, bool TrackOpen)
{
    public static string[] Select(IEnumerable<Project> projects, DateTimeOffset now, U9SyncTimingPolicy policy,
        string trigger, string? projectCode)
    {
        var today = DateOnly.FromDateTime(now.ToOffset(U9SyncSchedule.BeijingOffset).DateTime);
        var headers = projects as IReadOnlyCollection<Project> ?? projects.ToArray();
        var hasStart = TryParseMainProjectCode(policy.AutomaticStartProjectCode, out var series, out var minimum) &&
            trigger.StartsWith("Scheduled", StringComparison.Ordinal);
        var byId = hasStart ? headers.ToDictionary(p => p.Id) : null;
        return headers.Where(p => p.IsActive && !string.IsNullOrWhiteSpace(p.Code))
            .GroupBy(p => (p.OrganizationId, Root: p.RootProjectId ?? p.ParentProjectId ?? p.Id))
            .Where(group =>
            {
                if (trigger == "Full") return true;
                if (trigger == "Project")
                    return group.Any(p => string.Equals(p.Code.Trim(), projectCode, StringComparison.OrdinalIgnoreCase));
                if (byId is not null)
                {
                    var mainCode = byId.GetValueOrDefault(group.Key.Root)?.Code ?? group.First().Code.Split('-', 2)[0];
                    if (TryParseMainProjectCode(mainCode, out var prefix, out var number) &&
                        string.Equals(series, prefix, StringComparison.OrdinalIgnoreCase) && number < minimum)
                        return false;
                }
                // 历史项目的批量建档日期只在没有可用业务日期时使用。
                var business = group.SelectMany(p => new[] { p.DeliveryDate, p.HistoricalUpdatedDate, p.SignedDate }).Max();
                var date = business ?? group.Select(p => p.CreatedAt is { } created
                    ? DateOnly.FromDateTime(created.ToOffset(U9SyncSchedule.BeijingOffset).DateTime) : (DateOnly?)null).Max();
                var age = date.HasValue ? today.DayNumber - date.Value.DayNumber : 0;
                return trigger switch
                {
                    "ScheduledActive" => age <= policy.ActiveProjectDays,
                    "ScheduledOrdinary" => age > policy.ActiveProjectDays && age <= policy.OrdinaryProjectDays,
                    _ => age <= policy.OrdinaryProjectDays
                };
            }).SelectMany(group => group).Select(p => p.Code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static bool TryParseMainProjectCode(string? value, out string prefix, out ulong number)
    {
        prefix = "";
        number = 0;
        var code = value?.Trim() ?? "";
        var digit = 0;
        while (digit < code.Length && char.IsAsciiLetter(code[digit])) digit++;
        if (digit == 0 || digit > 12 || code.Length - digit is < 1 or > 18 ||
            !ulong.TryParse(code.AsSpan(digit), NumberStyles.None, CultureInfo.InvariantCulture, out number))
            return false;
        prefix = code[..digit];
        return true;
    }

    public static bool Open(string kind, int status, bool canceled, decimal ordered, decimal arrived) =>
        !canceled && (kind == "PR" && status is >= 0 and <= 2 ||
            kind == "PO" && (status is 0 or 1 || status == 2 && ordered > arrived));
}
