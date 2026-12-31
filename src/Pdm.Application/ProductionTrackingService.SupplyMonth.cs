using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record SupplyMonthQuery(DateOnly Month, string? Project = null, string? Supplier = null,
    string? Owner = null, string? Category = null, string? Priority = null, string? Search = null,
    string? Metric = null, string? Unit = null, string? IssueType = null, string? Party = null, int Page = 1);

public sealed record SupplyMonthOption(string Key, string Label);
public sealed record SupplyMonthFilters(SupplyMonthOption[] Projects, SupplyMonthOption[] Suppliers,
    ProductionScanUserOption[] Owners, string[] Categories, bool DirectoryVisible);
public sealed record SupplyMonthGroup(string Key, string Label, Dictionary<string, decimal> Counts,
    Dictionary<string, Dictionary<string, decimal>> Units)
{
    public string? Owner { get; init; }
    public string[] Collaborators { get; init; } = [];
    public string[] Categories { get; init; } = [];
}
public sealed record SupplyMonthDelay(string IssueType, string Party, int Batches);
public sealed record SupplyMonthSummary(SupplyMonthFilters Filters, SupplyMonthGroup Total,
    SupplyMonthGroup[] Projects, SupplyMonthGroup[] Suppliers, SupplyMonthGroup[] Trend, SupplyMonthDelay[] Delays);
public sealed record SupplyMonthEvent(Guid? Id, DateOnly Date, string Result, decimal Quantity, Guid? RoundId,
    int? Round, string? Reason);
public sealed record SupplyMonthRow(Guid ReleaseId, Guid LotId, string Project, string Package, string Drawing,
    string Revision, string Name, string Supplier, string Unit, decimal Quantity, DateOnly? Original, DateOnly? Promise,
    DateOnly? FullReceipt, DateOnly? ReworkPromise, string Stage, string? Review, bool CanTrace,
    Dictionary<string, decimal> Values, SupplyMonthEvent? Movement);
public sealed record SupplyMonthPage(int Page, int PageSize, int Total, SupplyMonthRow[] Rows);
public sealed record SupplyMonthReport(DateOnly Month, DateOnly Cutoff, SupplyMonthSummary? Summary, SupplyMonthPage? Details);

public sealed partial class ProductionTrackingService
{
    public async Task<SupplyMonthReport> SupplyMonthAsync(SupplyMonthQuery query, string actor, UserRole role, CancellationToken ct)
    {
        var company = TenantContext.CompanyId ?? throw new PdmRuleException("请先选择所属公司。");
        await RequirePermissionAsync(actor, role, ProductionCenterPermissions.SupplyView, ct);
        var today = SupplyRules.Day(clock.GetUtcNow());
        if (query.Month.Year is < 2 or >= 9999 || query.Priority is not (null or "" or "urgent" or "normal"))
            throw new PdmRuleException("请核对外协统计月份和紧急程度。");
        var start = new DateOnly(query.Month.Year, query.Month.Month, 1);
        var end = start.AddMonths(1).AddDays(-1);
        var cutoff = end < today ? end : today;
        var projects = (await repository.ListProjectNavigationForUserAsync(actor, role, ct))
            .Where(p => p.OrganizationId == company && HasStatusPermission(p, ProductionCenterPermissions.SupplyView))
            .ToDictionary(p => p.Id);
        var canViewDirectory = suppliers is not null && projects.Count > 0 &&
            await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductionSupplierView, ct);
        var catalog = suppliers is not null && projects.Count > 0 ? await suppliers.SupplyCatalogAsync(company, ct) : null;
        var directory = catalog?.Suppliers.ToDictionary(s => s.Id) ?? [];
        var records = projects.Count == 0 ? [] : (await store.ListSupplyAsync(company, projects.Keys.ToArray(), ct))
            .Where(r => r.State.CompanyId == company && projects.ContainsKey(r.State.ProjectId)
                && SupplyRules.NonStandard(r.State.Scope) && r.State.ReceivedAt is { } received && SupplyRules.Day(received) <= cutoff
                && (query.Metric is null || string.IsNullOrEmpty(query.Project) || r.State.ProjectId.ToString() == query.Project))
            .ToArray();
        if (query.Metric is not null) await FillMissingRevisionsAsync(records, ct);
        var report = new SupplyMonthBuilder(query, start, cutoff, canViewDirectory, catalog, directory);
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            var project = projects[record.State.ProjectId];
            var dated = MonthSnapshot(record, cutoff, today, out var reviews);
            var trace = HasStatusPermission(project, ProductionCenterPermissions.ExternalView);
            foreach (var row in SupplyRows(dated, project, directory, cutoff, false, history: true, includeTime: true,
                includeClosed: true, summaryOnly: query.Metric is null))
                report.Add(project.Id, row, trace, reviews.GetValueOrDefault(row.LotId));
        }
        return report.Build(SupplyPageSize);
    }

    // 不改制造快照。先按业务日截断，再让原有数量池和返工轮次逻辑计算当日余额。
    private static ProductionTrackingRecord MonthSnapshot(ProductionTrackingRecord record, DateOnly cutoff, DateOnly today,
        out Dictionary<Guid, string> reviews)
    {
        reviews = [];
        var state = record.State;
        bool Known(DateTimeOffset at) => SupplyRules.Day(at) <= cutoff;
        var status = state.PackageEvents.FirstOrDefault(e => !Known(e.OccurredAt))?.PreviousStatus ?? state.FlowStatus;
        var byLot = state.Movements.ToLookup(m => m.LotId);
        var decisions = state.RevisionDecisions.Where(d => !Known(d.DecidedAt)).Select(d => d.OldLotId).ToHashSet();
        var lots = new List<ProductionLot>();
        foreach (var lot in state.Lots.Where(l => l.Route == "External"))
        {
            var moves = byLot[lot.Id];
            var assigned = moves.FirstOrDefault(m => m.Kind == "Assigned");
            if (assigned is not null && !Known(assigned.OccurredAt)) continue;
            var changed = moves.Any(m => m.ResetsFlow && !Known(m.OccurredAt))
                || lot.SupplyArchives.Any(a => !Known(a.At));
            if (changed)
            {
                // 后来改派或重置的批次，不能将现在的供应商、数量和交期倒推到过去。
                reviews[lot.Id] = "分配已变化，原归属待核对";
                lots.Add(lot with { SupplierId = null, Supplier = "关联待核对", Supply = null,
                    Quantity = 0, PromisedOn = null, Frozen = true });
                continue;
            }
            var log = lot.Supply ?? SupplyLog.Start(lot);
            var later = log.Entries.FirstOrDefault(e => e.Kind == "Promise" && !Known(e.At));
            var promise = later is null ? lot.PromisedOn : later.Before;
            var entries = log.Entries.Where(e => Known(e.At)).ToArray();
            var paused = lot.Paused;
            if (cutoff < today)
            {
                var control = moves.LastOrDefault(m => m.Kind is "Pause" or "Resume" && Known(m.OccurredAt));
                paused = control is { Kind: "Pause", SourceKind: null };
                if (assigned is null && !moves.Any(m => Known(m.OccurredAt)))
                    reviews[lot.Id] = "缺少可核实的分配时间";
                if (lot.Frozen || decisions.Contains(lot.Id) || lot.Paused && !moves.Any(m => m.Kind == "Pause"))
                    reviews[lot.Id] = "暂停或冻结时点待核对";
            }
            lots.Add(lot with { PromisedOn = promise, Supply = log with { Entries = entries }, Paused = paused });
        }
        return record with { State = state with { FlowStatus = status, Lots = lots,
            Movements = state.Movements.Where(m => Known(m.OccurredAt)).ToArray() } };
    }
}
