using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record SupplierRecordsQuery(Guid? SupplierId = null, string View = "delivery", string? Search = null, int Page = 1);
public sealed record SupplierDeliveryRecord(decimal FirstDelivered, decimal FirstReceived, DateOnly? OriginalPromise,
    DateOnly? LatestPromise, DateOnly? FullReceipt, bool Pending, bool Overdue, bool CanOpenFollowUp);
public sealed record SupplierQualityResult(decimal OrdinaryPass, decimal Conceded, decimal Rework, decimal Returned, decimal Scrap);
public sealed record SupplierQualityRecord(SupplierQualityResult First, SupplierQualityResult Reinspection,
    SupplierQualityResult Unknown, int Rounds, DateTimeOffset? LastInspection);
public sealed record SupplierRecordRow(Guid ReleaseId, Guid LotId, string Project, string ProjectName, string Package,
    string Drawing, string Revision, string Name, string Supplier, string Unit, string Stage, decimal Quantity)
{
    public SupplierDeliveryRecord? Delivery { get; init; }
    public SupplierQualityRecord? Quality { get; init; }
}
public sealed record SupplierFirstPass(string Unit, decimal Pass, decimal Inspected);
public sealed record SupplierRecordsPage(bool CanRead, int Page, int PageSize, int Total, SupplierRecordRow[] Rows)
{
    public int Pending { get; init; }
    public int Overdue { get; init; }
    public SupplyOnTimeRate? OriginalOnTime { get; init; }
    public SupplyOnTimeRate? LatestOnTime { get; init; }
    public SupplierFirstPass[] FirstPass { get; init; } = [];
}

public sealed partial class ProductionTrackingService
{
    public async Task<SupplierRecordsPage> ReadSupplierRecordsAsync(SupplierRecordsQuery query, string actor, UserRole role,
        CancellationToken ct)
    {
        const int pageSize = 30;
        var company = TenantContext.CompanyId ?? throw new PdmRuleException("请先选择所属公司。");
        await RequirePermissionAsync(actor, role, PermissionCodes.ProductionSupplierView, ct);
        if (query.View is not ("delivery" or "quality"))
            throw new PdmRuleException("请选择交付记录或质检记录。");
        var delivery = query.View == "delivery";
        var permission = delivery ? ProductionCenterPermissions.SupplyView : ProductionCenterPermissions.ExternalView;
        var directory = suppliers is null ? new Dictionary<Guid, ProductionSupplier>() :
            (await suppliers.SupplyCatalogAsync(company, ct)).Suppliers.ToDictionary(item => item.Id);
        if (query.SupplierId is Guid supplierId && !directory.ContainsKey(supplierId))
            throw new PdmNotFoundException("当前公司没有该供应商。");
        var projects = (await repository.ListProjectNavigationForUserAsync(actor, role, ct))
            .Where(item => item.OrganizationId == company && HasStatusPermission(item, permission)).ToDictionary(item => item.Id);
        if (projects.Count == 0) return new(false, 1, pageSize, 0, []);

        var search = query.Search?.Trim();
        var today = SupplyRules.Day(clock.GetUtcNow());
        var scoped = (await store.ListSupplyAsync(company, projects.Keys.ToArray(), ct))
            .Where(record => record.State.CompanyId == company && projects.ContainsKey(record.State.ProjectId)
                && SupplyRules.NonStandard(record.State.Scope) && record.State.ReceivedAt.HasValue)
            .Select(record => FilterSupplierRecord(record, query.SupplierId, directory))
            .Where(record => record.State.Lots.Count > 0).ToArray();
        await FillMissingRevisionsAsync(scoped, ct);
        var rows = scoped.SelectMany(record => SupplierRows(record, projects[record.State.ProjectId], directory, today, delivery))
            .Where(row => string.IsNullOrEmpty(search) ||
                $"{row.Project} {row.ProjectName} {row.Package} {row.Drawing} {row.Revision} {row.Name} {row.Supplier} {row.LotId}"
                    .Contains(search, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(row => row.Delivery?.Overdue).ThenByDescending(row => row.Delivery?.Pending)
            .ThenByDescending(row => row.Quality?.LastInspection).ThenBy(row => row.Delivery?.LatestPromise)
            .ThenBy(row => row.Project).ThenBy(row => row.Package).ThenBy(row => row.Drawing).ThenBy(row => row.LotId).ToArray();
        var page = Math.Clamp(query.Page, 1, Math.Max(1, (rows.Length + pageSize - 1) / pageSize));
        var result = new SupplierRecordsPage(true, page, pageSize, rows.Length, rows.Skip((page - 1) * pageSize).Take(pageSize).ToArray());
        if (delivery)
        {
            var deliveries = rows.Select(row => row.Delivery!).ToArray();
            return result with
            {
                Pending = deliveries.Count(row => row.Pending), Overdue = deliveries.Count(row => row.Overdue),
                OriginalOnTime = SupplierOnTime(deliveries, row => row.OriginalPromise),
                LatestOnTime = SupplierOnTime(deliveries, row => row.LatestPromise)
            };
        }
        return result with
        {
            FirstPass = rows.GroupBy(row => row.Unit).Select(group =>
            {
                var first = group.Select(row => row.Quality!.First).ToArray();
                return new SupplierFirstPass(group.Key, first.Sum(row => row.OrdinaryPass),
                    first.Sum(row => row.OrdinaryPass + row.Conceded + row.Rework + row.Returned + row.Scrap));
            }).Where(rate => rate.Inspected > 0).ToArray()
        };
    }

    private static ProductionTrackingRecord FilterSupplierRecord(ProductionTrackingRecord record, Guid? supplierId,
        IReadOnlyDictionary<Guid, ProductionSupplier> directory)
    {
        var state = record.State;
        var validLines = state.Lines.Where(line => line.NameplateContent is null).Select(line => line.Id).ToHashSet();
        var lots = state.Lots.Where(lot => lot.Route == "External" && validLines.Contains(lot.LineId) &&
            (supplierId.HasValue ? lot.SupplierId == supplierId : !lot.SupplierId.HasValue || !directory.ContainsKey(lot.SupplierId.Value))).ToArray();
        var lineIds = lots.Select(lot => lot.LineId).ToHashSet();
        var lotIds = lots.Select(lot => lot.Id).ToHashSet();
        return record with { State = state with {
            Lots = lots, Lines = state.Lines.Where(line => lineIds.Contains(line.Id)).ToArray(),
            Movements = state.Movements.Where(move => lotIds.Contains(move.LotId)).ToArray()
        } };
    }

    private static IEnumerable<SupplierRecordRow> SupplierRows(ProductionTrackingRecord record, Project project,
        IReadOnlyDictionary<Guid, ProductionSupplier> directory, DateOnly today, bool delivery)
    {
        if (delivery)
        {
            foreach (var row in SupplyRows(record, project, directory, today, false, history: true, includeClosed: true))
            {
                var pending = row.Pending || row.Returning;
                var overdue = row.Pending && row.Alert == "已延期" || row.Returning && row.Rework?.Overdue == true;
                yield return new(row.ReleaseId, row.LotId, row.Project, row.ProjectName, row.Package, row.Drawing,
                    row.Revision, row.Name, row.Supplier, row.Unit, row.Stage, row.Quantity)
                {
                    Delivery = new(row.Events.Where(move => move.Kind == "ExternalDelivered").Sum(move => move.Quantity),
                        row.Events.Where(move => move.Kind == "QualityReceived").Sum(move => move.Quantity),
                        row.Log.Original, row.Promise, SupplyDeliveryReport.FullReceipt(row), pending, overdue,
                        row.Quantity > 0 && record.State.FlowStatus is not ("Offline" or "Cancelled"))
                };
            }
            yield break;
        }
        var state = record.State;
        var lines = state.Lines.ToDictionary(line => line.Id);
        var moves = state.Movements.ToLookup(move => move.LotId);
        foreach (var lot in state.Lots)
        {
            var local = state with { Lots = [lot], Movements = moves[lot.Id].ToArray() };
            var history = new SupplyHistory(includeTime: true);
            ExternalRework.Read(local, lot, history.Add);
            var inspections = history.Events.Where(move => ExternalRework.Inspection(move.Kind)).ToArray();
            if (inspections.Length == 0) continue;
            var line = lines[lot.LineId];
            var label = lot.SupplierId is Guid id && directory.TryGetValue(id, out var supplier) ? supplier.Name : lot.Supplier;
            var first = SupplierQuality(inspections.Where(move => !move.Reinspection && !move.SourceUnclear));
            var again = SupplierQuality(inspections.Where(move => move.Reinspection));
            var unknown = SupplierQuality(inspections.Where(move => move.SourceUnclear));
            yield return new(state.ReleasePackageId, lot.Id, project.Code, project.Name, state.PackageNumber,
                line.DrawingNumber, line.DisplayRevision ?? DrawingRevision.Display(line.Revision), line.Name,
                label ?? "供应商待补充", line.Unit, ProductionFlowRules.Stage(local, lot), lot.Quantity)
            {
                Quality = new(first, again, unknown, history.Events.Where(move => move.Kind == "Rework" && move.ReworkId.HasValue)
                    .Select(move => move.ReworkId).Distinct().Count(), inspections.Max(move => move.OccurredAt))
            };
        }
    }

    private static SupplierQualityResult SupplierQuality(IEnumerable<SupplyEvent> events)
    {
        var counts = events.GroupBy(move => move.Disposition ?? move.Kind)
            .ToDictionary(group => group.Key, group => group.Sum(move => move.Quantity));
        return new(counts.GetValueOrDefault("Pass"), counts.GetValueOrDefault(ExternalInspectionDisposition.Concession),
            counts.GetValueOrDefault("Rework"), counts.GetValueOrDefault(ExternalInspectionDisposition.Return), counts.GetValueOrDefault("Scrap"));
    }

    private static SupplyOnTimeRate SupplierOnTime(IEnumerable<SupplierDeliveryRecord> rows, Func<SupplierDeliveryRecord, DateOnly?> promise)
    {
        var sample = rows.Where(row => row.FullReceipt.HasValue && promise(row).HasValue).ToArray();
        return new(sample.Count(row => row.FullReceipt <= promise(row)), sample.Length);
    }
}
