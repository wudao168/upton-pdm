using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record SupplyVisitQuery(DateOnly? Month = null, string? Project = null, string? Supplier = null,
    string? Owner = null, string? Search = null, int Page = 1);
public sealed record SupplyVisitItem(Guid ReleaseId, Guid LotId, string Project, string Package, string Drawing,
    string Name, string Supplier, SupplyVisit Visit, int Photos);
public sealed record SupplyVisitStats(string Key, string Label, int Visits, int Days, int Projects, int Suppliers, int Photos);
public sealed record SupplyVisitReport(SupplyMonthOption[] Projects, SupplyMonthOption[] Suppliers, SupplyMonthOption[] Owners,
    SupplyVisitStats[] ByMonth, SupplyVisitStats[] ByOwner, SupplyVisitStats[] BySupplier, SupplyVisitStats Totals,
    int Page, int PageSize, SupplyVisitItem[] Rows);

public sealed partial class ProductionTrackingService
{
    private static bool CanReadSupplyVisits(Project project) =>
        HasStatusPermission(project, ProductionCenterPermissions.SupplyView)
        && project.EffectiveProjectPermissions.Contains(ProductionCenterPermissions.SupplyEvidenceView);

    private sealed record VisitRow(string Project, string Supplier, string Owner, string Month, SupplyVisitItem Item);

    public async Task<SupplyVisitReport> SupplyVisitsAsync(SupplyVisitQuery query, string actor, UserRole role, CancellationToken ct)
    {
        var company = TenantContext.CompanyId ?? throw new PdmRuleException("请先选择所属公司。");
        await RequirePermissionAsync(actor, role, ProductionCenterPermissions.SupplyView, ct);
        var projects = (await repository.ListProjectNavigationForUserAsync(actor, role, ct))
            .Where(p => p.OrganizationId == company && CanReadSupplyVisits(p)).ToDictionary(p => p.Id);
        if (projects.Count == 0) throw new UnauthorizedAccessException("当前账号没有可查看的外协现场记录。");
        var records = await store.ListSupplyAsync(company, projects.Keys.ToArray(), ct);
        var directory = suppliers is null || records.Count == 0 ? new Dictionary<Guid, ProductionSupplier>() :
            (await suppliers.SupplyCatalogAsync(company, ct)).Suppliers.ToDictionary(s => s.Id);
        var visible = directory.Count > 0 && await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductionSupplierView, ct);
        var projectLabels = new Dictionary<string, string>();
        var supplierLabels = new Dictionary<string, string>();
        var ownerLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var selected = new List<VisitRow>();
        var search = query.Search?.Trim();
        var month = query.Month?.ToString("yyyy-MM");
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            var state = record.State;
            if (state.CompanyId != company || !projects.TryGetValue(state.ProjectId, out var project) ||
                !SupplyRules.NonStandard(state.Scope) || !state.ReceivedAt.HasValue ||
                state.FlowStatus is "Offline" or "Cancelled") continue;
            var lines = state.Lines.Where(l => l.NameplateContent is null).ToDictionary(l => l.Id);
            var projectId = project.Id.ToString();
            foreach (var lot in state.Lots)
            {
                // 改派前的归档记录不归入新供应商。仅从当前分配的详情取现场记录，不返回价格、文件路径或操作回执。
                if (lot.Route != "External" || lot.SupplyDetail is not { Visits.Length: > 0 } detail ||
                    !lines.TryGetValue(lot.LineId, out var line)) continue;
                var supplier = SupplyLedger.Supplier(lot.SupplierId, lot.Supplier ?? "供应商待补充", directory, visible);
                var photoCounts = detail.Files.Where(f => f.VisitId.HasValue).ToLookup(f => f.VisitId!.Value);
                var creators = detail.Receipts.Where(r => r.Action == "Visit").ToDictionary(r => r.RequestId, r => r.Actor);
                var projectLabel = projectLabels[projectId] = $"{project.Code} · {project.Name}";
                supplierLabels[supplier.Key] = supplier.Label;
                foreach (var visit in detail.Visits)
                {
                    var owner = creators.GetValueOrDefault(visit.Id) ?? "@unknown";
                    var name = string.IsNullOrWhiteSpace(visit.Actor) || owner.Equals(visit.Actor, StringComparison.OrdinalIgnoreCase)
                        ? "姓名待补充" : visit.Actor;
                    ownerLabels[owner] = owner == "@unknown" ? "登记人待核对" : name;
                    var period = visit.Date.ToString("yyyy-MM");
                    if (month != null && period != month ||
                        !string.IsNullOrEmpty(query.Project) && query.Project != projectId ||
                        !string.IsNullOrEmpty(query.Supplier) && query.Supplier != supplier.Key ||
                        !string.IsNullOrEmpty(query.Owner) && !query.Owner.Equals(owner, StringComparison.OrdinalIgnoreCase) ||
                        !string.IsNullOrEmpty(search) && !$"{projectLabel} {state.PackageNumber} {lot.Id} {line.DrawingNumber} {line.Name} {supplier.Label} {name} {visit.Place} {visit.Purpose} {visit.Note} {visit.ApprovalRef}"
                            .Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
                    selected.Add(new(projectId, supplier.Key, owner, period, new(state.ReleasePackageId, lot.Id,
                        projectLabel, state.PackageNumber, line.DrawingNumber, line.Name, supplier.Label,
                        visit with { Actor = name }, photoCounts[visit.Id].Count())));
                }
            }
        }

        static SupplyMonthOption[] Options(Dictionary<string, string> labels) =>
            labels.OrderBy(x => x.Value).Select(x => new SupplyMonthOption(x.Key, x.Value)).ToArray();
        static SupplyVisitStats Stats(string key, string label, IEnumerable<VisitRow> rows) =>
            new(key, label, rows.Count(), rows.Select(r => r.Item.Visit.Date).Distinct().Count(),
                rows.Select(r => r.Project).Distinct().Count(), rows.Select(r => r.Supplier).Where(s => s != "unlinked").Distinct().Count(),
                rows.Sum(r => r.Item.Photos));
        SupplyVisitStats[] Groups(Func<VisitRow, string> key, Dictionary<string, string> labels) =>
            selected.GroupBy(key, StringComparer.OrdinalIgnoreCase).Select(g => Stats(g.Key, labels[g.Key], g))
                .OrderByDescending(g => g.Visits).ThenBy(g => g.Label).ToArray();
        var page = Math.Clamp(query.Page, 1, Math.Max(1, (selected.Count + SupplyPageSize - 1) / SupplyPageSize));
        return new(Options(projectLabels), Options(supplierLabels), Options(ownerLabels),
            selected.GroupBy(r => r.Month).OrderByDescending(g => g.Key).Select(g => Stats(g.Key, g.Key, g)).ToArray(),
            Groups(r => r.Owner, ownerLabels), Groups(r => r.Supplier, supplierLabels), Stats("", "合计", selected),
            page, SupplyPageSize, selected.OrderByDescending(r => r.Item.Visit.Date).ThenByDescending(r => r.Item.Visit.RecordedAt)
                .ThenBy(r => r.Item.LotId).ThenBy(r => r.Item.Visit.Id).Skip((page - 1) * SupplyPageSize)
                .Take(SupplyPageSize).Select(r => r.Item).ToArray());
    }
}
