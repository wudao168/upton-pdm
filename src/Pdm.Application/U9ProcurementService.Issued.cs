using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed partial class U9ProcurementService
{
    private readonly record struct DemandKey(Guid ProjectId, string Material);

    // 先用本轮仍有效的单据计算净出库。不要用上轮的完成标记过滤变更查询，否则退料和撤销无法重开。
    private async Task ReuseIssuedAsync(IProcurementReadStore store, Guid baseline, string organization,
        IReadOnlyList<Project> headers, string[] codes, List<U9ProcurementSourceRow> rows, CancellationToken ct)
    {
        using var stage = U9SyncTrace.Stage("核对已出库需求");
        var selected = codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byCode = headers.Where(p => !string.IsNullOrWhiteSpace(p.Code) && selected.Contains(p.Code.Trim()))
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
        var ids = net.Where(pair => pair.Value > 0).Select(pair => pair.Key.ProjectId).Distinct().ToArray();
        if (ids.Length == 0) return;

        var complete = await CompletedDemandAsync(ids, net, ct);
        if (complete.Count == 0) return;
        var candidates = IssuedCandidates(organization, rows, complete, Key);
        await ReuseBaselineAsync(store, baseline, organization, rows, candidates, ct);
    }

    private async Task<HashSet<DemandKey>> CompletedDemandAsync(Guid[] ids, Dictionary<DemandKey, decimal> net, CancellationToken ct)
    {
        var complete = new HashSet<DemandKey>();
        using var demandStage = U9SyncTrace.Stage("汇总出库对应的发布需求");
        foreach (var batch in ids.Chunk(100))
        {
            var releases = await repository.ListPublishedProcurementPackagesAsync(batch, ct);
            var lines = releases.GroupBy(package => package.ProjectId)
                .SelectMany(group => PublishedDemand(group.ToArray()).Where(line => line.IsPurchase && !line.IsDemandCanceled)
                    .Select(line => (ProjectId: group.Key, line.Item, line.Quantity))).ToArray();
            var links = await materials.FindMaterialCodesBySourceBomItemsAsync(lines.Where(line => line.Item.OutsidePurchaseOrigin is null)
                .Select(line => line.Item.Id).Distinct().ToArray(), ct);
            var demand = new Dictionary<DemandKey, decimal>();
            foreach (var (projectId, item, quantity) in lines)
            {
                var linked = item.OutsidePurchaseOrigin is null ? Clean(links.GetValueOrDefault(item.Id)) : null;
                var key = new DemandKey(projectId, (linked ?? item.DrawingNumber.Trim()).ToUpperInvariant());
                demand[key] = demand.GetValueOrDefault(key) + quantity;
            }
            foreach (var (key, required) in demand)
                if (required > 0 && net.GetValueOrDefault(key) >= required) complete.Add(key);
        }
        return complete;
    }

    private static Dictionary<string, List<int>> IssuedCandidates(string organization, List<U9ProcurementSourceRow> rows,
        HashSet<DemandKey> complete, Func<U9ProcurementSourceRow, DemandKey?> resolve)
    {
        // 无项目号的采购行可按同料号的来源请购归属。显式项目与来源相冲突时照常同步。
        var requests = new Dictionary<string, DemandKey>(StringComparer.Ordinal);
        var candidates = new Dictionary<string, List<int>>();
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
            if (!candidates.TryGetValue(row.RecordKind, out var indexes)) candidates[row.RecordKind] = indexes = [];
            indexes.Add(i);
        }

        return candidates;
    }

    private static async Task ReuseBaselineAsync(IProcurementReadStore store, Guid baseline, string organization,
        List<U9ProcurementSourceRow> rows, Dictionary<string, List<int>> candidates, CancellationToken ct)
    {
        // 只复用同一快照中内容一致的行。新增、改量、改挂或缺少基线的行仍走原路径。
        using var compare = U9SyncTrace.Stage("核对已出库快照");
        var reused = 0;
        foreach (var (kind, indexes) in candidates)
        foreach (var batch in indexes.Chunk(1000))
        {
            var previous = await store.ReadIssuedBaselineAsync(baseline, organization, kind,
                batch.Select(i => rows[i].LineId).ToArray(), ct);
            var lookup = previous.ToDictionary(row => row.LineId, StringComparer.Ordinal);
            foreach (var index in batch)
            {
                var row = rows[index];
                if (!lookup.TryGetValue(row.LineId, out var old) || old.SnapshotRunId != baseline) continue;
                if (kind == "PO") row = row with { DeliveryDate = old.DeliveryDate, LatestDeliveryDate = old.LatestDeliveryDate };
                if (ToLiveSnapshot(row, old.RefreshedAt) with { SnapshotRunId = baseline } != old) continue;
                rows[index] = row with { RetainFromSnapshot = baseline };
                reused++;
            }
        }
        U9SyncTrace.Count("复用已出库明细", reused);
    }
}
