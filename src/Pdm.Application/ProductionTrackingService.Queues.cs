using System.Text.Json.Serialization;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record QualityLot(Guid ReleaseId, Guid LotId, string Project, string Package, string Route,
    string Drawing, string Name, string Revision, string Unit, string? Supplier, decimal Received, decimal Qualified,
    decimal ToReceive, decimal ToInspect, string Stage)
{
    public decimal Conceded { get; init; }
    public decimal ToReceiveAgain { get; init; }
    public decimal ToReinspect { get; init; }
    public string? ReworkReason { get; init; }
}

public sealed record SupplyTotals(string Unit, decimal Required, decimal Delivered, decimal Received, decimal Qualified,
    decimal Rework, decimal Scrap)
{
    public decimal Conceded { get; init; }
    public decimal Returned { get; init; }
}
public sealed record SupplyProjectSummary(string Project, string Name, int Drawings, int Ready, int Held, SupplyTotals[] Totals)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SupplyDeliveryOverview? Overview { get; init; }
}

public sealed partial class ProductionTrackingService
{
    // 旧流转记录缺少展示版次时才读冻结版本。同一项目多个发布包共用一次读取。
    private async Task FillMissingRevisionsAsync(ProductionTrackingRecord[] records, CancellationToken ct)
    {
        var missing = Enumerable.Range(0, records.Length).Where(i => records[i].State.Lines
            .Any(line => string.IsNullOrWhiteSpace(line.DisplayRevision) && DrawingRevision.IsWork(line.Revision)
                && line.SourceBomItemIds.Count > 0)).GroupBy(i => records[i].State.ProjectId);
        foreach (var group in missing)
        {
            var packages = (await repository.ListProductionDrawingPackagesAsync(group.Key, ct))
                .Where(p => p.ProjectId == group.Key).ToDictionary(p => p.Id);
            foreach (var i in group)
                if (packages.TryGetValue(records[i].State.ReleasePackageId, out var package))
                    records[i] = WithDrawingRevisions(records[i], package);
        }
    }

    public async Task<SupplyProjectSummary[]> SupplySummaryAsync(DateOnly? month, string actor, UserRole role, CancellationToken ct)
    {
        var (today, rows, _, _) = await SupplyDataAsync(actor, role, ct, summary: true, history: month.HasValue,
            includeSuppliers: !month.HasValue);
        return SummarizeSupply(rows, month, today);
    }

    internal static SupplyProjectSummary[] SummarizeSupply(IEnumerable<SupplyRow> rows, DateOnly? month, DateOnly today)
    {
        var result = new List<SupplyProjectSummary>();
        foreach (var project in rows.GroupBy(r => r.Project).OrderBy(g => g.Key))
        {
            var active = project.Where(r => r.Active && r.Quantity > 0).ToArray();
            var drawings = active.GroupBy(r => !string.IsNullOrWhiteSpace(r.Drawing) ? r.Drawing.Trim()
                : !string.IsNullOrWhiteSpace(r.MaterialCode) ? r.MaterialCode : r.LotId.ToString(), StringComparer.OrdinalIgnoreCase).ToArray();
            SupplyTotals[] totals;
            if (month is DateOnly period)
            {
                // 按有效流水的发生日归属月份，保留当月已全数报废的质量记录。
                totals = project.SelectMany(row => row.Events.Where(e => e.Date.Year == period.Year && e.Date.Month == period.Month
                        && e.Kind is "ExternalDelivered" or "QualityReceived" or "Pass" or "Rework" or "Scrap" or "StageScrap")
                    .Select(e => (row.Unit, Event: e))).GroupBy(x => x.Unit).Select(group =>
                    {
                        decimal Sum(string kind) => group.Where(x => x.Event.Kind == kind && x.Event.Disposition is null).Sum(x => x.Event.Quantity);
                        decimal Disposition(string kind) => group.Where(x => x.Event.Disposition == kind).Sum(x => x.Event.Quantity);
                        return new SupplyTotals(group.Key, 0, Sum("ExternalDelivered"), Sum("QualityReceived"),
                            Sum("Pass"), Sum("Rework"), Sum("Scrap") + Sum("StageScrap"))
                        { Conceded = Disposition(ExternalInspectionDisposition.Concession), Returned = Disposition(ExternalInspectionDisposition.Return) };
                    }).ToArray();
                if (totals.Length == 0) continue;
            }
            else totals = active.GroupBy(r => r.Unit).Select(g => new SupplyTotals(g.Key, g.Sum(r => r.Quantity),
                g.Sum(r => r.Delivered), 0, g.Sum(r => r.Qualified), 0, 0)
                { Conceded = g.Sum(r => r.Conceded) }).ToArray();
            result.Add(new(project.Key, project.First().ProjectName, drawings.Length,
                drawings.Count(g => g.All(r => r.Qualified + r.Conceded >= r.Quantity)), project.Count(r => !r.Active), totals)
            {
                Overview = month.HasValue ? null : SupplyDeliveryReport.Build(active, today)
            });
        }
        return result.ToArray();
    }

    public async Task<QualityLot[]> QualityAsync(string actor, UserRole role, CancellationToken ct)
    {
        var company = TenantContext.CompanyId ?? throw new PdmRuleException("请先选择所属公司。");
        await RequirePermissionAsync(actor, role, PermissionCodes.ProductionInspect, ct);
        var projects = (await repository.ListProjectNavigationForUserAsync(actor, role, ct))
            .Where(p => p.OrganizationId == company && p.IsActive && p.CanReadContent).Select(p => p.Id).ToHashSet();
        if (projects.Count == 0) return [];
        var catalog = await store.ScanCatalogAsync(company, ct);
        var records = (await store.ListCompanyAsync(company, ct)).Where(r => r.State.CompanyId == company
            && projects.Contains(r.State.ProjectId) && r.State.ReceivedAt.HasValue && r.State.Lots.Count != 0
            && ProductionTrackingRules.IsActive(r.State)).OrderByDescending(r => r.State.PublishedAt).ToArray();
        await FillMissingRevisionsAsync(records, ct);
        return records.SelectMany(r => QualityRows(ProductionDepartmentFlow.ApplyCatalog(r.State, catalog))).ToArray();
    }

    internal static IEnumerable<QualityLot> QualityRows(ProductionTrackingState state)
    {
        var lines = state.Lines.ToDictionary(l => l.Id);
        var moves = state.Movements.ToLookup(m => m.LotId);
        foreach (var lot in state.Lots)
        {
            if (!lines.TryGetValue(lot.LineId, out var line) || lot.Route == "External" &&
                (!SupplyRules.NonStandard(state.Scope) || line.NameplateContent is not null)) continue;
            var local = state with { Lots = [lot], Movements = moves[lot.Id].ToArray() };
            var quantities = ProductionQuantityFlow.Pools(local, lot);
            var receive = ProductionQuantityFlow.Remaining(local, lot, "QualityReceived", prepared: quantities);
            var inspect = ProductionQuantityFlow.Remaining(local, lot, "Pass", prepared: quantities);
            var again = ProductionQuantityFlow.Available(local, lot, quantities, ExternalRework.Delivery);
            var recheck = ProductionQuantityFlow.Available(local, lot, quantities, ExternalRework.Receipt);
            var received = ProductionTrackingRules.Total(local, lot.Id, "QualityReceived");
            var accepted = ProductionQuantityFlow.Qualified(local, lot);
            var conceded = ExternalInspectionDisposition.Conceded(local, lot);
            var qualified = accepted - conceded;
            if (receive == 0 && inspect == 0 && again == 0 && recheck == 0 && received == 0 && accepted == 0) continue;
            yield return new(state.ReleasePackageId, lot.Id, state.ProjectCode, state.PackageNumber, lot.Route,
                line.DrawingNumber, line.Name, line.DisplayRevision ?? DrawingRevision.Display(line.Revision), line.Unit,
                lot.Supplier, received, qualified, receive + again, inspect + recheck, ProductionFlowRules.Stage(local, lot))
            {
                Conceded = conceded,
                ToReceiveAgain = again, ToReinspect = recheck,
                ReworkReason = again + recheck > 0 ? ExternalRework.Read(local, lot).Reason : null
            };
        }
    }
}
