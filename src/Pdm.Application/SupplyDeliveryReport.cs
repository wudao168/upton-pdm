namespace Upton.Pdm.Application;

public sealed record SupplyDeliveryCounts(int Batches, int Completed, int Overdue, int DueToday, int DueThree,
    int DueWeek, int Unconfirmed, int UrgentOpen, int CompleteData);
public sealed record SupplyOnTimeRate(int OnTime, int Sample);
public sealed record SupplySupplierDelivery(string Supplier, int Batches, int Overdue);
public sealed record SupplyReleaseMonth(DateOnly Month, bool Urgent, bool Regular);
public sealed record SupplyDelayCategory(string Category, int Count);
public sealed record SupplyBottleneck(Guid LotId, string Drawing, string Name, string Revision, string Package,
    string Supplier, string Owner, DateOnly? Promise, string Status, int DelayDays, string Stage, decimal Remaining, string Unit);

public sealed record SupplyDeliveryOverview(DateOnly Today, SupplyDeliveryCounts Counts, SupplyOnTimeRate OriginalOnTime,
    SupplyOnTimeRate LatestOnTime, DateOnly? LatestPromise, string[] Owners, SupplySupplierDelivery[] Suppliers,
    SupplyReleaseMonth[] ReleaseMonths, SupplyDelayCategory[] DelayCategories, SupplyBottleneck[] Bottlenecks);

internal static class SupplyDeliveryReport
{
    internal sealed record Batch(SupplyRow Row, decimal Remaining, DateOnly? Promise, string? Alert,
        DateOnly? FullReceipt, string DataStatus)
    {
        public bool Overdue => Alert == "已延期";
        public bool CompleteData => DataStatus == "完整";
    }

    internal static SupplyDeliveryOverview Build(SupplyRow[] active, DateOnly today)
    {
        var batches = active.Select(row => Read(row, today)).ToArray();
        var pending = batches.Where(batch => batch.Remaining > 0).ToArray();
        var overdue = pending.Where(batch => batch.Overdue).ToArray();
        var counts = new SupplyDeliveryCounts(batches.Length, batches.Length - pending.Length, overdue.Length,
            pending.Count(batch => batch.Alert == "今日到期"), pending.Count(batch => batch.Alert == "3天内到期"),
            pending.Count(batch => batch.Alert == "7天内到期"), pending.Count(batch => batch.Alert == "待确认"),
            pending.Count(batch => batch.Row.Urgent), batches.Count(batch => batch.CompleteData));
        var suppliers = batches.Where(batch => !string.IsNullOrWhiteSpace(batch.Row.Supplier) && batch.Row.Supplier != "供应商待补充")
            .GroupBy(batch => batch.Row.Supplier, StringComparer.OrdinalIgnoreCase)
            .Select(group => new SupplySupplierDelivery(group.Key, group.Count(), group.Count(batch => batch.Overdue)))
            .ToArray();
        var months = active.Where(row => row.DrawingIssuedOn.HasValue)
            .GroupBy(row => new DateOnly(row.DrawingIssuedOn!.Value.Year, row.DrawingIssuedOn.Value.Month, 1))
            .Select(group => new SupplyReleaseMonth(group.Key, group.Any(row => row.Urgent), group.Any(row => !row.Urgent)))
            .OrderBy(month => month.Month).ToArray();
        var delays = overdue.GroupBy(batch => batch.Row.Log.OpenIssues().LastOrDefault()?.IssueType ?? "未登记异常类型")
            .Select(group => new SupplyDelayCategory(group.Key, group.Count())).ToArray();
        var bottlenecks = pending.OrderBy(batch => AlertRank(batch.Alert)).ThenByDescending(batch => batch.Row.Urgent)
            .ThenBy(batch => batch.Promise).ThenBy(batch => batch.Row.Drawing).ThenBy(batch => batch.Row.LotId)
            .Take(8).Select(batch => new SupplyBottleneck(batch.Row.LotId, batch.Row.Drawing, batch.Row.Name,
                batch.Row.Revision, batch.Row.Package, batch.Row.Supplier, batch.Row.OwnerName, batch.Promise,
                batch.Alert ?? batch.Row.Stage, batch.Overdue ? today.DayNumber - batch.Promise!.Value.DayNumber : 0,
                batch.Row.Stage, batch.Remaining, batch.Row.Unit)).ToArray();
        var owners = active.Where(row => !string.IsNullOrWhiteSpace(row.Owner)).Select(row => row.OwnerName)
            .Distinct().Order().ToArray();
        return new(today, counts, OnTime(batches, row => row.Log.Original), OnTime(batches, row => row.Promise),
            active.SelectMany(row => new[] { row.Promise, row.Returning ? row.Rework!.Promise : null }).Max(),
            owners, suppliers, months, delays, bottlenecks);
    }

    internal static Batch Read(SupplyRow row, DateOnly today)
    {
        var shortage = Math.Max(0, row.Quantity - row.Qualified - row.Conceded);
        var promise = row.Promise;
        string? alert = row.Pending ? row.Alert : null;
        if (row.Returning)
        {
            var returnPromise = row.Rework!.Promise;
            var returnAlert = SupplyRules.Alert(returnPromise, today);
            // 同一批仍待首交和重交时只计一次，按较紧的交期显示瓶颈。
            if (AlertRank(returnAlert) <= AlertRank(alert))
                (promise, alert) = (returnPromise, returnAlert);
        }
        var fullReceipt = FullReceipt(row);
        var confirmed = row.Returning && promise == row.Rework!.Promise ? row.ReworkConfirmedOn : row.Last;
        var status = !row.Active ? "暂停或变更中" : !promise.HasValue ? "缺承诺交期"
            : string.IsNullOrWhiteSpace(row.Owner) ? "缺分管人员"
            : shortage == 0 && !fullReceipt.HasValue ? "缺首收齐套日期"
            : shortage > 0 && !confirmed.HasValue ? "缺确认日期" : "完整";
        return new(row, shortage, promise, alert, fullReceipt, status);
    }

    internal static DateOnly? FullReceipt(SupplyRow row) => FullReceiptEvent(row)?.Date;

    internal static SupplyEvent? FullReceiptEvent(SupplyRow row)
    {
        if (row.Quantity <= 0) return null;
        decimal received = 0;
        foreach (var move in row.Events)
        {
            if (move.Kind != "QualityReceived") continue;
            received += move.Quantity;
            if (received >= row.Quantity) return move;
        }
        return null;
    }

    private static SupplyOnTimeRate OnTime(IEnumerable<Batch> batches, Func<SupplyRow, DateOnly?> promise)
    {
        int onTime = 0, sample = 0;
        foreach (var batch in batches)
        {
            if (batch.FullReceipt is not DateOnly received || promise(batch.Row) is not DateOnly expected) continue;
            sample++;
            if (received <= expected) onTime++;
        }
        return new(onTime, sample);
    }

    private static int AlertRank(string? alert) => alert switch
    {
        "已延期" => 0,
        "待确认" => 1,
        "今日到期" => 2,
        "3天内到期" => 3,
        "7天内到期" => 4,
        "正常" => 5,
        _ => 6
    };
}
