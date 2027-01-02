using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class U9ProcurementService
{
    private readonly record struct DemandKey(Guid ProjectId, string Material);

    // 先用本轮仍有效的单据计算净出库。不要用上轮的完成标记过滤变更查询，否则退料和撤销无法重开。
    private async Task ReuseIssuedAsync(IProcurementReadStore store, Guid baseline, string organization,
        IReadOnlyList<Project> headers, string[] codes, List<U9ProcurementSourceRow> rows, CancellationToken ct)
    {
        using var stage = U9SyncTrace.Stage("核对单据完成状态");
        var selectedProjects = codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byCode = headers.Where(p => !string.IsNullOrWhiteSpace(p.Code) && selectedProjects.Contains(p.Code.Trim()))
            .GroupBy(p => p.Code.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1 && group.First().IsActive)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var scopes = new Dictionary<string, (Guid Id, ProcurementListScope Scope)>(StringComparer.OrdinalIgnoreCase);
        var byId = byCode.Values.ToDictionary(p => p.Id);
        foreach (var (code, project) in byCode)
        {
            if (project.ParentProjectId is null)
                scopes[code] = (project.Id, new(code, null, []));
            else if (byId.TryGetValue(project.RootProjectId ?? project.ParentProjectId.Value, out var root)
                && root.OrganizationId == project.OrganizationId)
                scopes[code] = (project.Id, new(root.Code, code, []));
        }

        DemandKey? Key(U9ProcurementSourceRow row)
        {
            if (row.OrganizationCode != organization) return null;
            var project = Clean(row.ProjectCode);
            var child = Clean(row.Subproject);
            // 子项目号直接出现在项目栏时，制番号可能另有内容，仍须计入该子项目的负数出库。
            if ((!scopes.TryGetValue(project ?? "", out var entry) || entry.Scope.ChildCode is null && child is not null)
                && !scopes.TryGetValue(child ?? "", out entry)) return null;
            if (!entry.Scope.ContainsProject(project, child, row.MovementDate.HasValue)) return null;
            return new(entry.Id, row.MaterialCode.Trim().ToUpperInvariant());
        }

        var net = new Dictionary<DemandKey, decimal>();
        // 实体查询已按组织、单据类型和行 ID 去重，且已过滤未审核、取消的出库单。
        foreach (var row in rows)
            if (U9ProcurementRecordKinds.IsOutbound(row.RecordKind) && !row.IsCanceled && row.MovementDate.HasValue
                && row.MovementQuantity is decimal quantity && Key(row) is { } key)
                net[key] = net.GetValueOrDefault(key) + quantity;
        // 单据行可独立完成。部分收货、撤销、退货和异常关闭不以同料号另一行的完成状态抵扣。
        var reviewed = await store.ReviewedOrderIdsAsync(organization, ct);
        var receipts = rows.Select((row, i) => (row, i)).Where(x => x.row.RecordKind == "RCV")
            .ToLookup(x => x.row.SourcePoLineId ?? "", StringComparer.Ordinal);
        var uncertain = receipts[""].Where(x => x.row.MovementQuantity < 0)
            .Select(x => x.row.MaterialCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var requests = rows.Where(r => r.RecordKind == "PR").ToDictionary(r => r.LineId, StringComparer.Ordinal);
        var closed = new Dictionary<int, DemandKey>();
        var received = new Dictionary<DemandKey, decimal>();
        var blocked = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var po = rows[i];
            if (po.RecordKind != "PO") continue;
            var evidence = receipts[po.LineId];
            var key = Key(po);
            requests.TryGetValue(po.SourcePrLineId ?? "", out var pr);
            if (po.IsCanceled || po.LineStatus is 4 or 5 || reviewed.Contains(po.LineId) ||
                uncertain.Contains(po.MaterialCode) || po.ArrivedQuantity < 0 ||
                pr is { IsCanceled: true } or { LineStatus: 4 or 5 } ||
                evidence.Any(x => x.row.IsCanceled || x.row.MovementQuantity is null or <= 0 ||
                    x.row.MaterialCode != po.MaterialCode || x.row.OrganizationCode != organization))
            {
                blocked.Add(po.LineId);
                continue;
            }
            if (po.LineStatus != 3) continue;
            if (po.PurchaseQuantity <= 0 || po.ArrivedQuantity != po.PurchaseQuantity ||
                evidence.Sum(x => x.row.MovementQuantity) != po.PurchaseQuantity ||
                key is null || evidence.Any(x => Key(x.row) != key) ||
                po.SourcePrLineId is not null && pr is null ||
                pr is not null && (Key(pr) != key || pr.MaterialCode != po.MaterialCode || pr.LineStatus != 3))
            {
                blocked.Add(po.LineId);
                continue;
            }
            closed.Add(i, key.Value);
            received[key.Value] = received.GetValueOrDefault(key.Value) + po.PurchaseQuantity;
        }
        var ids = net.Keys.Concat(received.Keys).Select(pair => pair.ProjectId).Distinct().ToArray();
        var demand = await PublishedQuantitiesAsync(ids, ct);
        var complete = demand.Where(pair => pair.Value > 0 && net.GetValueOrDefault(pair.Key) >= pair.Value)
            .Select(pair => pair.Key).ToHashSet();
        var selected = IssuedCandidates(organization, rows, complete, Key);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.RecordKind == "PR" && row.LineStatus == 3 && !row.IsCanceled && Key(row).HasValue)
                selected.Add(i);
            if (row.IsCanceled || row.RecordKind == "PO" && blocked.Contains(row.LineId)
                || row.RecordKind == "PR" && row.LineStatus is 4 or 5
                || row.RecordKind == "RCV" && (row.MovementQuantity is null or <= 0 ||
                    blocked.Contains(row.SourcePoLineId ?? "")))
                selected.Remove(i);
        }
        foreach (var (i, key) in closed)
        {
            // 发布增补形成新缺口、已发料后退回或冲销时，恢复跟踪受影响采购行。
            var required = demand.GetValueOrDefault(key);
            if (required > received[key] || required > 0 && net.ContainsKey(key) && !complete.Contains(key)) continue;
            selected.Add(i);
            foreach (var entry in receipts[rows[i].LineId]) selected.Add(entry.i);
        }
        await ReuseBaselineAsync(store, baseline, organization, rows, selected, ct);
    }

    private async Task<Dictionary<DemandKey, decimal>> PublishedQuantitiesAsync(Guid[] ids, CancellationToken ct)
    {
        var demand = new Dictionary<DemandKey, decimal>();
        using var demandStage = U9SyncTrace.Stage("汇总出库对应的发布需求");
        foreach (var batch in ids.Chunk(100))
        {
            var releases = await repository.ListPublishedProcurementPackagesAsync(batch, ct);
            var lines = releases.GroupBy(package => package.ProjectId)
                .SelectMany(group => PublishedDemand(group.ToArray()).Where(line => line.IsPurchase && !line.IsDemandCanceled)
                    .Select(line => (ProjectId: group.Key, line.Item, line.Quantity))).ToArray();
            var links = await materials.FindMaterialCodesBySourceBomItemsAsync(lines.Where(line => line.Item.OutsidePurchaseOrigin is null)
                .Select(line => line.Item.Id).Distinct().ToArray(), ct);

            foreach (var (projectId, item, quantity) in lines)
            {
                var linked = item.OutsidePurchaseOrigin is null ? Clean(links.GetValueOrDefault(item.Id)) : null;
                var key = new DemandKey(projectId, (linked ?? item.DrawingNumber.Trim()).ToUpperInvariant());
                demand[key] = demand.GetValueOrDefault(key) + quantity;
            }
        }
        return demand;
    }

    private static HashSet<int> IssuedCandidates(string organization, List<U9ProcurementSourceRow> rows,
        HashSet<DemandKey> complete, Func<U9ProcurementSourceRow, DemandKey?> resolve)
    {
        // 无项目号的采购行可按同料号的来源请购归属。显式项目与来源相冲突时照常同步。
        var requests = new Dictionary<string, DemandKey>(StringComparer.Ordinal);
        var candidates = new HashSet<int>();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.OrganizationCode != organization) continue;
            var key = resolve(row);
            if (row.RecordKind == "PR" && key.HasValue) requests[row.LineId] = key.Value;
            if (row.RecordKind == "PO" && row.SourcePrLineId is { } source && requests.TryGetValue(source, out var request))
            {
                if (!key.HasValue && Clean(row.ProjectCode) is null && Clean(row.Subproject) is null) key = request;
                if (key != request || !string.Equals(request.Material, row.MaterialCode.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            }
            if (!key.HasValue || !complete.Contains(key.Value)) continue;
            candidates.Add(i);
        }

        return candidates;
    }

    private static async Task ReuseBaselineAsync(IProcurementReadStore store, Guid baseline, string organization,
        List<U9ProcurementSourceRow> rows, HashSet<int> candidates, CancellationToken ct)
    {
        // 只复用同一快照中内容一致的行。新增、改量、改挂或缺少基线的行仍走原路径。
        using var compare = U9SyncTrace.Stage("核对已完成单据快照");
        var reused = 0;
        var changedOrders = new HashSet<string>(StringComparer.Ordinal);
        var changedRequests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in candidates.GroupBy(i => rows[i].RecordKind).OrderBy(g => g.Key == "PO"))
        foreach (var batch in group.Chunk(1000))
        {
            var kind = group.Key;
            var previous = await store.ReadIssuedBaselineAsync(baseline, organization, kind,
                batch.Select(i => rows[i].LineId).ToArray(), ct);
            var lookup = previous.ToDictionary(row => row.LineId, StringComparer.Ordinal);
            foreach (var index in batch)
            {
                var row = rows[index];
                if (kind == "PO" && (changedOrders.Contains(row.LineId) || changedRequests.Contains(row.SourcePrLineId ?? ""))) continue;
                if (lookup.TryGetValue(row.LineId, out var old) && kind == "PO")
                    row = row with { DeliveryDate = old.DeliveryDate, LatestDeliveryDate = old.LatestDeliveryDate };
                if (old is null || old.SnapshotRunId != baseline || ToLiveSnapshot(row, old.RefreshedAt) with { SnapshotRunId = baseline } != old)
                {
                    if (kind == "RCV" && row.SourcePoLineId is { } po) changedOrders.Add(po);
                    if (kind == "PR") changedRequests.Add(row.LineId);
                    continue;
                }
                rows[index] = row with { RetainFromSnapshot = baseline };
                reused++;
            }
        }
        U9SyncTrace.Count("复用已完成单据明细", reused);
    }
}
