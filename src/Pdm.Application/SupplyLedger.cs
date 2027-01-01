using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

internal static class SupplyLedger
{
    private static readonly string[] Metrics = ["全部", "待交货", "待跟进", "已延期", "今日到期", "3天内到期",
        "7天内到期", "未结异常", "加急", "风险", "待确认", "节点逾期", "已交货", "返工待交货", "返工逾期",
        "返工待收货", "待复检", "已验收", "暂停或变更中", "已改期"];

    internal static SupplyMonthOption Supplier(Guid? id, string name, IReadOnlyDictionary<Guid, ProductionSupplier> directory, bool visible)
    {
        var supplier = directory.GetValueOrDefault(id ?? Guid.Empty);
        if (supplier is null) return new("unlinked", "供应商待核对");
        return new(supplier.Id.ToString(), visible ? $"{supplier.Code} · {supplier.Name}" : name);
    }

    internal static bool MatchesOwner(SupplyRow row, ProductionSupplier? supplier, string? owner) =>
        string.IsNullOrEmpty(owner) || (owner == "@none" ? string.IsNullOrWhiteSpace(row.Owner) :
            string.Equals(owner, row.Owner, StringComparison.OrdinalIgnoreCase) ||
            supplier?.Collaborators.Any(p => p.Username.Equals(owner, StringComparison.OrdinalIgnoreCase)) == true);

    internal static bool MatchesSearch(SupplyRow row, string? search, string label) =>
        string.IsNullOrEmpty(search) || Guid.TryParse(search, out var id) && id == row.LotId ||
        $"{row.Project} {row.ProjectName} {row.Package} {row.MaterialCode} {row.Drawing} {row.Revision} {row.Name} {row.Supplier} {label} {row.OwnerName} {row.LotId}"
            .Contains(search, StringComparison.OrdinalIgnoreCase);

    private static int? Variance(SupplyDeliveryReport.Batch batch, DateOnly today) =>
        batch.Row.Promise is { } due && (batch.FullReceipt.HasValue || batch.Row.Active)
            ? (batch.FullReceipt ?? today).DayNumber - due.DayNumber : null;

    private static SupplyRow WithProgress(SupplyDeliveryReport.Batch batch, DateOnly today)
    {
        var r = batch.Row;
        // 首收齐套只核算首次交付，返工各轮承诺、重交、重收独立展示。
        return r with { Progress = new(r.DrawingIssuedOn, batch.FullReceipt,
            r.Promise?.DayNumber - r.DrawingIssuedOn?.DayNumber, Variance(batch, today), batch.DataStatus,
            r.Events.Where(e => e.Kind == "QualityReceived").Sum(e => e.Quantity),
            r.Log.Entries.Count(e => e.Kind == "Promise" && e.Before.HasValue && e.Before != e.After),
            r.Log.Entries.LastOrDefault(e => e.Kind == "Contact")?.Text) };
    }

    internal static SupplyBoard Build(SupplyQuery filter, DateOnly today, SupplyRow[] all,
        IReadOnlyDictionary<Guid, ProductionSupplier> directory, bool visible, string actor, int size)
    {
        if (filter.DueFrom > filter.DueTo || filter.Priority is not (null or "" or "normal" or "urgent")
            || filter.Sort is not (null or "" or "due" or "variance" or "follow" or "issued")
            || filter.Metric is {Length: > 0} metric && !Metrics.Contains(metric))
            throw new PdmRuleException("请核对交期范围和外协筛选条件。");
        var search = filter.Search?.Trim();
        var owners = new Dictionary<string, ProductionScanUserOption>(StringComparer.OrdinalIgnoreCase);
        var options = new Dictionary<string, SupplyMonthOption>();
        var projects = new HashSet<string>();
        var suppliers = new HashSet<string>();
        var counts = Metrics.ToDictionary(key => key, _ => 0);
        var selected = new List<SupplyDeliveryReport.Batch>();
        foreach (var row in all)
        {
            var option = Supplier(row.SupplierId, row.Supplier, directory, visible);
            options[option.Key] = option;
            suppliers.Add(row.Supplier);
            projects.Add(row.Project);
            if (row.Owner.Length > 0) owners[row.Owner] = new(row.Owner, row.OwnerName);
            var supplier = visible ? directory.GetValueOrDefault(row.SupplierId ?? Guid.Empty) : null;
            if (supplier is not null)
                foreach (var person in supplier.Collaborators) owners[person.Username] = person;
            if (!string.IsNullOrEmpty(filter.SupplierKey) && filter.SupplierKey != option.Key ||
                !string.IsNullOrEmpty(filter.Supplier) && row.Supplier != filter.Supplier ||
                !string.IsNullOrEmpty(filter.Project) && row.Project != filter.Project ||
                !MatchesOwner(row, supplier, filter.Owner == "@mine" ? actor : filter.Owner) ||
                !string.IsNullOrEmpty(filter.Category) && (row.Log.Category.Length == 0 ? "未分类" : row.Log.Category) != filter.Category ||
                filter.Priority == "urgent" && !row.Urgent || filter.Priority == "normal" && row.Urgent ||
                !MatchesSearch(row, search, option.Label)) continue;
            var batch = SupplyDeliveryReport.Read(row, today);
            if (filter.DueFrom.HasValue && !(batch.Promise >= filter.DueFrom) ||
                filter.DueTo.HasValue && !(batch.Promise <= filter.DueTo) ||
                !string.IsNullOrEmpty(filter.Completeness) && batch.DataStatus != filter.Completeness) continue;
            bool Match(string? key) => key switch
            {
                "已验收" => batch.Remaining == 0,
                "暂停或变更中" => !row.Active,
                "已改期" => row.Log.Entries.Any(e => e.Kind == "Promise" && e.Before.HasValue && e.Before != e.After),
                _ => row.Matches(key, today)
            };
            foreach (var key in Metrics) if (Match(key)) counts[key]++;
            if (Match(filter.Metric)) selected.Add(batch);
        }
        var sorted = filter.Sort switch
        {
            "due" => selected.OrderBy(b => b.Promise ?? DateOnly.MaxValue),
            "variance" => selected.OrderByDescending(b => Variance(b, today)),
            "issued" => selected.OrderByDescending(b => b.Row.DrawingIssuedOn),
            "follow" => selected.OrderBy(b => Math.Min(b.Row.Next?.DayNumber ?? int.MaxValue, b.Row.Rework?.Next?.DayNumber ?? int.MaxValue)),
            _ => selected.OrderByDescending(b => b.Row.Risk).ThenByDescending(b => b.Row.Returning)
                .ThenByDescending(b => b.Row.Pending).ThenBy(b => b.Promise)
        };
        var page = Math.Clamp(filter.Page, 1, Math.Max(1, (selected.Count + size - 1) / size));
        return new(today, counts, selected.Count, page, size,
            sorted.ThenBy(b => b.Row.LotId).Skip((page - 1) * size).Take(size).Select(b => WithProgress(b, today)).ToArray(),
            suppliers.Order().ToArray(), owners.Values.OrderBy(o => o.DisplayName).ToArray(), projects.Order().ToArray(),
            SupplyRules.Templates, SupplyRules.Channels, counts["已验收"], counts["全部"])
        {
            SupplierOptions = options.Values.OrderBy(o => o.Label).ToArray(), DirectoryVisible = visible
        };
    }
}
