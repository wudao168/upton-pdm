using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class ManufacturingProcurementTracking
{
    // 保留每个批次的原始流水顺序，避免每个图号重新扫描整包。
    public static IEnumerable<ProductionTrackingState> SplitByLine(ProductionTrackingState state)
    {
        if (state.Lines.Count <= 1) { if (state.Lines.Count == 1) yield return state; yield break; }
        var lots = state.Lots.ToLookup(l => l.LineId);
        var movements = state.Movements.ToLookup(m => m.LotId);
        var cancellations = state.DemandCancellations.ToLookup(d => d.LineId);
        foreach (var line in state.Lines)
        {
            var group = lots[line.Id].ToArray();
            yield return state with
            {
                Lines = [line], Lots = group, Movements = group.SelectMany(l => movements[l.Id]).ToArray(),
                DemandCancellations = cancellations[line.Id].ToArray()
            };
        }
    }

    public static ProjectProcurementTrackingItem Row(Project root, Project project, ReleasePackage package,
        ProductionLine line, ProductionTrackingState? state, BomItem? item, DateOnly? assembly, DateOnly? commissioning, DateOnly? asOf = null, bool follow = false)
    {
        state ??= new(package.Id, project.Id, project.OrganizationId ?? Guid.Empty, project.Code, project.Name,
            package.Number, package.Scope, package.PublishedAt!.Value, [line], [], []);
        var demand = ProductionTrackingRules.EffectiveDemand(state, line);
        var lineLots = state.Lots.Where(lot => lot.LineId == line.Id).ToArray();
        var byLot = state.Movements.ToLookup(m => m.LotId);
        var movements = new List<ProductionMovement>();
        var batches = lineLots.Select(lot =>
        {
            var local = state with { Lines = [line], Lots = [lot], Movements = byLot[lot.Id].ToArray() };
            movements.AddRange(ProductionFlowRules.ActiveMovements(local, lot.Id));
            decimal Total(string kind) => ProductionTrackingRules.Total(local, lot.Id, kind);
            var quantity = state.FlowStatus == "Cancelled" ? Total("Issue")
                : Math.Max(0, lot.Quantity - Total("Cancelled") - Total("Transferred") - Total("TaskCancelled"));
            var external = ExternalRework.Applies(local, lot) && quantity > 0
                ? ExternalProgress(local, lot, line, asOf ?? SupplyRules.Day(DateTimeOffset.UtcNow), follow) : null;
            var conceded = ExternalInspectionDisposition.Conceded(local, lot);
            var qualifiedQuantity = ProductionQuantityFlow.Qualified(local, lot);
            var stage = ProductionFlowRules.Stage(local, lot);
            if (external is not null && stage is "外协待交货" or "待质检收料" or "质检中" or "返工待交货" or "返工待收货" or "待复检")
                stage = ExternalStage(external, quantity, qualifiedQuantity - conceded, conceded, stage);
            return new ManufacturingBatch(lot.Id, lot.Route, quantity, stage,
                lot.Supplier, lot.Assignee, lot.PromisedOn, Math.Min(quantity, Total("ExternalDelivered")),
                Math.Min(quantity, Total("QualityReceived")), qualifiedQuantity, Math.Min(quantity, Total("Issue")),
                local.Movements.OrderBy(m => m.OccurredAt).ToArray())
            { ConcededQuantity = conceded, External = external };
        }).ToArray();
        var active = batches.Where(b => b.Quantity > 0).ToArray();
        var assigned = ProductionTrackingRules.Assigned(state, line.Id);
        var pending = state.FlowStatus != "Cancelled" && (state.Lots.Any(lot => lot.LineId == line.Id && lot.Frozen)
            || line.ReleaseDemandLimit.HasValue && assigned > demand);
        var qualified = Math.Min(demand, active.Sum(b => b.QualifiedQuantity));
        var issued = Math.Min(demand, active.Sum(b => b.IssuedQuantity));
        var submitted = Math.Min(demand, active.Sum(b => b.SubmittedQuantity));
        var remaining = active.Where(b => b.QualifiedQuantity < b.Quantity).ToArray();
        var forecastBatches = remaining.Length > 0 ? remaining : active;
        var dates = forecastBatches.SelectMany(b => b.External is { PendingResubmit: > 0 } ext && follow
            ? ext.PendingDelivery > 0 ? new[] { b.PromisedOn, ext.ReworkPromise } : [ext.ReworkPromise]
            : [b.PromisedOn]).ToArray();
        var forecast = ProductionTrackingRules.IsActive(state) && assigned >= demand && dates.Length > 0 && dates.All(d => d.HasValue)
            ? dates.Max() : null;
        var statuses = active.Select(b => b.Status).Distinct().ToArray();
        var status = !ProductionTrackingRules.IsActive(state) ? ProductionTrackingRules.FlowStatusText(state)
            : pending ? "变更待处理" : demand <= 0 ? "已取消／转版" : state.ReceivedAt is null ? "待生产接收" : assigned <= 0 ? "待分配"
            : active.Any(b => b.Status is "变更待处理" or "已暂停" or "部分暂停" or "返工中") ? string.Join("、", statuses)
            : issued >= demand ? "已领用" : qualified >= demand ? active.Any(b => b.ConcededQuantity > 0) ? "齐套待领用／含让步接收" : "合格齐套待领用"
            : ProductionTrackingRules.Unassigned(state, line) > 0 && movements.Any(m => m.Kind is "Scrap" or "StageScrap" or "TaskCancelled") ? "数量不足，待补齐"
            : assigned < demand ? "部分分配" : statuses.Length == 1 ? statuses[0] : "分批流转";
        DateTimeOffset? Last(string kind) => movements.Where(m => m.Kind == kind).Select(m => (DateTimeOffset?)m.OccurredAt).Max();
        var revision = !DrawingRevision.IsWork(line.Revision) ? DrawingRevision.Display(line.Revision)
            : item is null ? line.DisplayRevision ?? DrawingRevision.Display(line.Revision) : BomDrawingRevision.ForPackage(item, package);
        var tracking = new ManufacturingTracking(package.Id, line.Id, revision, state.PublishedAt, state.ReceivedAt,
            status, assigned, submitted, qualified, issued, line.RequiredOn, forecast,
            Join(active.Select(b => b.Assignee)), Join(active.Select(b => b.Supplier)),
            movements.Where(m => !string.IsNullOrWhiteSpace(m.Note)).OrderByDescending(m => m.OccurredAt).FirstOrDefault()?.Note,
            Last("Pass"), Last("Issue"), batches) { FlowStatus = state.FlowStatus, ConcededQuantity = Math.Min(qualified, active.Sum(b => b.ConcededQuantity)) };
        return new(0, root.Code, project.ParentProjectId is null ? null : project.Code,
            line.MaterialCode, line.Name, line.DrawingNumber, item?.Remark, item?.Brand, demand,
            "非标件", package.Number, [], "", null, [], "", 0, 0, null, null, null, null, null, [])
        {
            Manufacturing = tracking, ImpactStage = item?.ImpactStage,
            AssemblyStartDate = assembly, CommissioningStartDate = commissioning,
            IsFullyReceived = !pending && demand > 0 && qualified >= demand,
            IsDemandCanceled = !pending && demand <= 0,
            HasDeliveryDelay = ProductionTrackingRules.IsActive(state) && qualified < demand && line.RequiredOn.HasValue && remaining.Length > 0
                && dates.Any(d => d > line.RequiredOn)
        };
    }

    private static string ExternalStage(ExternalMaterialProgress e, decimal quantity, decimal passed, decimal conceded, string fallback)
    {
        var labels = new List<string>();
        if (passed > 0) labels.Add("部分合格");
        if (conceded > 0) labels.Add("含让步接收");
        if (e.PendingDelivery > 0) labels.Add(e.PendingDelivery < quantity ? "部分交货" :
            e.Node is not null && e.Node != "未计划" ? "外协加工中" : "外协待交货");
        if (e.PendingReceipt > 0) labels.Add("待质检收料");
        if (e.PendingInspection > 0) labels.Add("待检验");
        if (e.PendingResubmit > 0)
        {
            var round = e.Rounds.LastOrDefault();
            labels.Add(round?.Returned > 0 ? round.Rework > 0 ? "返工／退货待补交" : "退货待补交" : "返工待交货");
        }
        if (e.PendingReentry > 0) labels.Add("返工待收货");
        if (e.PendingReinspection > 0) labels.Add("待复检");
        return labels.Count == 0 ? fallback : string.Join("、", labels);
    }

    private static ExternalMaterialProgress ExternalProgress(ProductionTrackingState local, ProductionLot lot, ProductionLine line,
        DateOnly today, bool follow)
    {
        var pools = ProductionQuantityFlow.Pools(local, lot);
        decimal Pending(string kind) => pools.Where(p => p.Kind == kind).Sum(p => p.Quantity);
        var history = new SupplyHistory(true);
        var rework = ExternalRework.Read(local, lot, history.Add);
        var log = follow ? lot.Supply ?? SupplyLog.Start(lot) : SupplyLog.Start(lot);
        var active = ProductionTrackingRules.IsActive(local) && !lot.Frozen && !lot.Paused && !pools.Any(p => p.PausedQuantity > 0);
        var due = Pending("Assigned");
        var node = log.Nodes.FirstOrDefault(n => n.Actual is null);
        var contact = log.Entries.LastOrDefault(e => e.Kind == "Contact");
        var dates = log.Entries.Where(e => e.ReworkId.HasValue).ToLookup(e => e.ReworkId!.Value);
        var events = history.Events;
        var byRound = events.Where(e => e.ReworkId.HasValue).ToLookup(e => e.ReworkId!.Value);
        var tests = events.Where(e => e.Reinspection && ExternalRework.Inspection(e.Kind))
            .ToLookup(e => e.Kind == "Rework" ? e.PreviousReworkId : e.ReworkId);
        var rounds = events.Where(e => e.Kind == "Rework" && e.ReworkId.HasValue).Select(e => e.ReworkId!.Value)
            .Distinct().Select((id, index) =>
            {
                var entries = dates[id];
                var promise = entries.LastOrDefault(e => e.Kind == "ReworkPromise")?.After;
                var last = entries.LastOrDefault(e => e.Kind == "ReworkContact");
                var moves = byRound[id];
                var rejected = moves.Where(e => e.Kind == "Rework").ToArray();
                var returned = rejected.Where(e => e.Disposition == ExternalInspectionDisposition.Return).Sum(e => e.Quantity);
                return new ManufacturingRound(index + 1, rejected.Sum(e => e.Quantity) - returned, returned,
                    moves.Where(e => e.Kind == ExternalRework.Delivery).Sum(e => e.Quantity),
                    moves.Where(e => e.Kind == ExternalRework.Receipt).Sum(e => e.Quantity),
                    tests[id].Sum(e => e.Quantity), promise, Confirmed(last),
                    follow && active && rework.Cycle == id && rework.ToDeliver > 0
                        ? SupplyRules.Next(today, promise, last, line.Priority == "Urgent") : null);
            }).ToArray();
        var current = rounds.LastOrDefault();
        return new(due, Pending("ExternalDelivered"), Pending("QualityReceived"), rework.ToDeliver, rework.ToReceive,
            rework.ToInspect, events.Where(e => e.Kind is "Scrap" or "StageScrap").Sum(e => e.Quantity),
            !follow ? null : node?.Name ?? (log.Nodes.Length > 0 ? "节点完成" : "未计划"),
            active && due > 0 && node?.Planned < today, follow ? log.OpenIssues().Length : null,
            Confirmed(contact), follow && active && due > 0 ? SupplyRules.Next(today, lot.PromisedOn, contact, line.Priority == "Urgent") : null,
            current?.Promise, rounds)
        {
            Holds = pools.Where(p => p.PausedQuantity > 0).Select(p => new ManufacturingHold(p.Name, p.PausedQuantity)).ToArray()
        };

        static DateOnly? Confirmed(SupplyEntry? entry) => entry is null ? null : entry.ConfirmedOn ?? SupplyRules.Day(entry.At);
    }

    private static string? Join(IEnumerable<string?> values)
    {
        var text = string.Join("；", values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase));
        return text.Length == 0 ? null : text;
    }
}
