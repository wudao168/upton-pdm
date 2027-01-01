using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record SelfBoardReport(DateOnly Today, SelfBoardLot[] Lots, ProductionCapacityDay[]? Capacity);
public sealed record SelfBoardLot(Guid ReleaseId, Guid LotId, Guid ProjectId, string Project, string Package,
    string Drawing, string Revision, string Name, string Unit, decimal Assigned, decimal Quantity, decimal Qualified,
    DateOnly? Required, DateOnly? Promised, DateOnly? Received, DateOnly? Passed, string Stage, bool Blocked,
    string[] Pending, string? Resource, ProductionScheduleSlot[] Schedule, SelfBoardDecision[] Decisions);
public sealed record SelfBoardDecision(DateOnly Date, string Kind, decimal Quantity, string Source);

public sealed partial class ProductionTrackingService
{
    public async Task<SelfBoardReport> SelfBoardAsync(string actor, UserRole role, CancellationToken ct)
    {
        var company = TenantContext.CompanyId ?? throw new PdmRuleException("请先选择所属公司。");
        await RequirePermissionAsync(actor, role, ProductionCenterPermissions.SelfBoardView, ct);
        await RequirePermissionAsync(actor, role, ProductionCenterPermissions.SelfView, ct);
        var projects = (await repository.ListProjectNavigationForUserAsync(actor, role, ct))
            .Where(p => p.OrganizationId == company && HasStatusPermission(p, ProductionCenterPermissions.SelfBoardView)
                && p.EffectiveProjectPermissions.Contains(ProductionCenterPermissions.SelfView)
                && p.EffectiveProjectPermissions.Contains(PermissionCodes.ProjectView)).ToDictionary(p => p.Id);
        var today = SupplyRules.Day(clock.GetUtcNow());
        if (projects.Count == 0) return new(today, [], null);
        var capacity = await repository.HasUserPermissionAsync(actor, role, ProductionCenterPermissions.CapacityView, ct)
            || await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductionCapacityManage, ct);
        var catalog = await store.ScanCatalogAsync(company, ct);
        var records = (await store.ListSelfAsync(company, projects.Keys.ToArray(), ct))
            .Where(r => r.State.CompanyId == company && projects.ContainsKey(r.State.ProjectId)
                && SupplyRules.NonStandard(r.State.Scope) && r.State.ReceivedAt.HasValue
                && !ProductionTrackingRules.IsTerminal(r.State)).ToArray();
        await FillMissingRevisionsAsync(records, ct);
        var result = new List<SelfBoardLot>();
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            var state = ProductionDepartmentFlow.ApplyCatalog(record.State, catalog);
            var project = projects[state.ProjectId];
            result.AddRange(SelfBoardRows(state, project.Code + " · " + project.Name, capacity));
        }
        var calendar = capacity ? await store.CapacityAsync(company, ct) : null;
        return new(today, result.ToArray(), calendar?.CompanyId == company ? calendar.Days.ToArray() : null);
    }

    public static IEnumerable<SelfBoardLot> SelfBoardRows(ProductionTrackingState state, string project, bool showHours)
    {
        var lines = state.Lines.ToDictionary(l => l.Id);
        var moves = state.Movements.ToLookup(m => m.LotId);
        foreach (var lot in state.Lots)
        {
            if (lot.Route != "Self" || !lines.TryGetValue(lot.LineId, out var line) || line.NameplateContent is not null) continue;
            var local = state with { Lots = [lot], Lines = [line], Movements = moves[lot.Id].ToArray() };
            var active = ProductionFlowRules.ActiveMovements(local, lot.Id).ToArray();
            var quantity = ProductionTrackingRules.Assigned(local, line.Id);
            var decisions = SelfDecisions(active).ToArray();
            if (quantity <= 0 && decisions.Length == 0 && lot.Schedule.Count == 0) continue;
            var qualified = Math.Min(quantity, ProductionQuantityFlow.Qualified(local, lot));
            var pools = ProductionQuantityFlow.Pools(local, lot).Where(p => p.Quantity > 0 && p.Kind != "Pass").ToArray();
            var blocked = !ProductionTrackingRules.IsActive(state) || lot.Frozen || lot.Paused || pools.Any(p => p.PausedQuantity > 0);
            var pending = new HashSet<string>();
            var steps = ProductionQuantityFlow.Steps(local, lot);
            foreach (var pool in pools.Where(p => p.Quantity > p.PausedQuantity))
            {
                var next = pool.Kind == "Assigned" ? 0 : Array.IndexOf(steps, pool.Kind) + 1;
                // 与收货检验共用配置。部门交接模式下包装接收之后即可收料。
                pending.Add(pool.Kind switch
                {
                    "Rework" => "rework",
                    "Assigned" when steps.FirstOrDefault() == "ProductionReceived" => "sign",
                    "ProductionReceived" when lot.Schedule.Count == 0 => "plan",
                    _ when steps.ElementAtOrDefault(next) is "QualityReceived" or "Pass" => "inspect",
                    _ => "work"
                });
            }
            if (quantity <= qualified || lot.Frozen || lot.Paused || !ProductionTrackingRules.IsActive(state)) pending.Clear();
            var schedule = lot.Schedule.Select(s => showHours ? s : s with { Hours = 0 }).ToArray();
            yield return new(state.ReleasePackageId, lot.Id, state.ProjectId, project, state.PackageNumber, line.DrawingNumber,
                line.DisplayRevision ?? DrawingRevision.Display(line.Revision), line.Name, line.Unit, lot.Quantity, quantity,
                qualified, line.RequiredOn, lot.PromisedOn, FullDate("QualityReceived"), qualified < quantity ? null : FullDate("Pass"),
                ProductionTrackingRules.IsActive(state) ? ProductionFlowRules.Stage(local, lot) : ProductionTrackingRules.FlowStatusText(state),
                blocked, pending.ToArray(), lot.ResourceGroupId ?? schedule.FirstOrDefault()?.ResourceGroupId, schedule, decisions);

            DateOnly? FullDate(string kind)
            {
                if (quantity <= 0) return null;
                decimal cumulative = 0;
                foreach (var move in active)
                {
                    if (move.Kind != kind) continue;
                    cumulative += move.Quantity;
                    if (cumulative >= quantity) return IsOpening(move) ? null : SupplyRules.Day(move.OccurredAt);
                }
                return null;
            }
        }
    }

    private static bool IsOpening(ProductionMovement move) => move.Note?.StartsWith("期初核对：", StringComparison.Ordinal) == true;

    // 自制返工完成直接回到待检池。两种来源混合时，直到余额清空都不推测检验顺序。
    private static IEnumerable<SelfBoardDecision> SelfDecisions(ProductionMovement[] active)
    {
        decimal first = 0, again = 0, unknown = 0;
        foreach (var move in active)
        {
            if (move.Kind == "QualityReceived") first += move.Quantity;
            if (move.Kind == "ReworkCompleted") again += move.Quantity;
            if (move.Kind == "StageScrap")
                yield return new(SupplyRules.Day(move.OccurredAt), move.Kind, move.Quantity, "stage");
            var inspection = move.Kind is "Pass" or "Rework" or "Scrap";
            if (!inspection && !(ProductionQuantityFlow.IsRemoval(move.Kind) && move.SourceKind == "QualityReceived")) continue;
            var source = unknown > 0 || IsOpening(move) ? "unknown"
                : first >= move.Quantity && again == 0 ? "first"
                : again >= move.Quantity && first == 0 ? "again" : "unknown";
            if (inspection) yield return new(SupplyRules.Day(move.OccurredAt), move.Kind, move.Quantity, source);
            if (source == "first") first -= move.Quantity;
            else if (source == "again") again -= move.Quantity;
            else
            {
                unknown = Math.Max(0, unknown + first + again - move.Quantity);
                first = again = 0;
            }
        }
    }
}
