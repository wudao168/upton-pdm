using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProductionBomImpact(IReadOnlyList<Guid> SourceBomItemIds, IReadOnlyList<Guid> SourceTrackingIds,
    string MaterialCode, decimal Required, decimal Assigned, decimal Issued, decimal Frozen, decimal Excess);

public sealed partial class ProductionTrackingService
{
    // 只读投影。不得借历史检查补建跟踪单、修改分配或代替现场取消、退料。
    public async Task<IReadOnlyList<ProductionBomImpact>> ReadBomImpactAsync(Guid projectId, string actor, CancellationToken ct)
    {
        var project = await RequireReleaseReadAsync(projectId, actor, ReleaseReadAccess.StatusOrOperation, ct,
            PermissionCodes.ProductionStatusView);
        if (TenantContext.CompanyId is Guid company && project.OrganizationId != company)
            throw new UnauthorizedAccessException("当前公司无权查看该项目生产需求。");
        var packages = (await repository.ListReleasePackagesAsync(projectId, ct))
            .Where(p => p.State == ReleasePackageState.Published && TrackedScope(p.Scope))
            .OrderBy(p => p.PublishedAt).ThenBy(p => p.CreatedAt).ThenBy(p => p.Number, StringComparer.Ordinal).ToArray();
        var records = (await store.ListProjectAsync(projectId, ct)).ToDictionary(r => r.State.ReleasePackageId);
        var limits = DemandLimits(packages, records);
        var result = new List<ProductionBomImpact>();
        foreach (var package in packages.Where(p => p.Scope != ReleaseScope.Nameplate))
        {
            if (!records.TryGetValue(package.Id, out var record)) continue;
            var state = record.State;
            foreach (var source in state.Lines)
            {
                var line = ApplyLimit(source, limits);
                var required = ProductionTrackingRules.EffectiveDemand(state, line);
                var assigned = ProductionTrackingRules.Assigned(state, line.Id);
                var frozen = state.Lots.Where(lot => lot.LineId == line.Id && lot.Frozen)
                    .Sum(lot => ProductionTrackingRules.OutstandingForChange(state, lot));
                result.Add(new(line.SourceBomItemIds, line.SourceTrackingIds, line.MaterialCode, required, assigned,
                    ProductionTrackingRules.Issued(state, line.Id), frozen, Math.Max(0, assigned - required)));
            }
        }
        return result;
    }

    private sealed record Reduction(decimal Limit, Guid PackageId);
    private static ProductionLine ApplyLimit(ProductionLine line, Dictionary<Guid, Reduction> limits) =>
        limits.TryGetValue(line.Id, out var value)
            ? line with { ReleaseDemandLimit = value.Limit, ReductionPackageId = value.PackageId }
            : line with { ReleaseDemandLimit = null, ReductionPackageId = null };

    // 沿发布顺序重算，每次减量只扣一次。优先冲减未分配量，再冻结已分配批次等待人工处置。
    // 后续增量由新包承担，不恢复旧单额度。不改写原始数量或任何已执行流水。
    private static Dictionary<Guid, Reduction> DemandLimits(ReleasePackage[] packages,
        Dictionary<Guid, ProductionTrackingRecord> records)
    {
        var limits = new Dictionary<Guid, Reduction>();
        var earlier = new List<(ReleasePackage Pack, ProductionTrackingState State, ProductionLine Line)>();
        foreach (var change in packages)
        {
            if (change.Scope == ReleaseScope.Nameplate) continue;
            if (change.Scope is ReleaseScope.NonStandardSupplement or ReleaseScope.NonStandardWithDrawing)
            {
                var comparison = ReleaseQuantityComparison.Compare(change, BomKind.NonStandard, packages);
                var sources = comparison.Current.Concat(comparison.Previous).ToLookup(BomReleaseAggregation.MaterialKey);
                foreach (var delta in comparison.Lines.Where(d => d.ReducedDemand > 0))
                {
                    var tracking = sources[delta.MaterialKey].Select(i => i.ReleaseTrackingId).Where(id => id != Guid.Empty).ToHashSet();
                    var candidates = earlier.Where(r => (!change.RootDocumentId.HasValue || !r.Pack.RootDocumentId.HasValue ||
                            r.Pack.RootDocumentId == change.RootDocumentId)
                        && (r.Line.MaterialKey == delta.MaterialKey ||
                            (U9UnitCatalog.NormalizeBomUnit(r.Line.Unit) == delta.UnitCode && r.Line.SourceTrackingIds.Any(tracking.Contains))))
                        .Reverse().ToArray();
                    var remaining = delta.ReducedDemand;
                    foreach (var unallocatedOnly in new[] { true, false })
                    foreach (var (_, state, line) in candidates)
                    {
                        if (remaining <= 0) break;
                        var limit = limits.GetValueOrDefault(line.Id)?.Limit ?? line.RequiredQuantity;
                        var floor = unallocatedOnly ? ProductionTrackingRules.Assigned(state, line.Id) : 0;
                        var reduce = Math.Min(remaining, Math.Max(0, limit - floor));
                        if (reduce <= 0) continue;
                        limits[line.Id] = new(limit - reduce, change.Id);
                        remaining -= reduce;
                    }
                }
            }
            foreach (var (_, state, line) in earlier.Where(r => r.Line.SupersededByPackageId == change.Id))
            {
                var ceiling = limits.GetValueOrDefault(line.Id)?.Limit ?? line.RequiredQuantity;
                limits[line.Id] = new(Math.Min(ceiling, ProductionTrackingRules.Assigned(state, line.Id)), change.Id);
            }
            if (records.TryGetValue(change.Id, out var record))
                earlier.AddRange(record.State.Lines.Select(line => (change, record.State, line)));
        }
        return limits;
    }

    private static Dictionary<string, BomItem[]> RevisionGroups(ReleasePackage change)
    {
        var selected = change.SelectedBomItemIds.ToHashSet();
        return ProductionDrawingQuantities.FrozenItems(change).GroupBy(BomReleaseAggregation.MaterialKey)
            .Where(group => group.Any(item => selected.Contains(item.Id)) && group.Select(item => item.Revision).Distinct().Count() == 1)
            .ToDictionary(group => group.Key, group => group.ToArray());
    }

    // 同料号升版不一定有增量。只把未分配余额转给新版，已分配的批次仍走原变更处置流程。
    // 新旧两张跟踪单同时做版本校验和提交，旧行保留原始数量和承接包标记，避免刷新时重复结转。
    private async Task RouteRevisionRemaindersAsync(ReleasePackage[] packages,
        Dictionary<Guid, ProductionTrackingRecord> records, CancellationToken ct)
    {
        for (var index = 1; index < packages.Length; index++)
        {
            var change = packages[index];
            if (change.Scope != ReleaseScope.NonStandardSupplement || !records.TryGetValue(change.Id, out var next)
                || !ProductionTrackingRules.IsActive(next.State)) continue;
            var groups = RevisionGroups(change);
            if (groups.Count == 0) continue;
            Dictionary<Guid, Reduction>? applied = null;
            foreach (var previous in ReleaseQuantityComparison.PreviousPublishedPackages(change, packages))
            {
                if (previous.Scope == ReleaseScope.Nameplate || !records.TryGetValue(previous.Id, out var old)
                    || !ProductionTrackingRules.IsActive(old.State)) continue;
                var oldLines = old.State.Lines.ToArray();
                var newLines = next.State.Lines.ToList();
                var changed = false;
                for (var i = 0; i < oldLines.Length; i++)
                {
                    var line = oldLines[i];
                    if (line.SupersededByPackageId.HasValue || !groups.TryGetValue(line.MaterialKey, out var group)
                        || line.Revision == group[0].Revision) continue;
                    applied ??= DemandLimits(packages[..(index + 1)], records);
                    var limited = ApplyLimit(line, applied);
                    var remainder = ProductionTrackingRules.Unassigned(old.State, limited);
                    oldLines[i] = limited with { SupersededByPackageId = change.Id, ReductionPackageId = change.Id,
                        ReleaseDemandLimit = Math.Min(ProductionTrackingRules.EffectiveDemand(old.State, limited),
                            ProductionTrackingRules.Assigned(old.State, line.Id)) };
                    changed = true;
                    if (remainder <= 0) continue;
                    var position = newLines.FindIndex(row => row.MaterialKey == line.MaterialKey && row.Revision == group[0].Revision);
                    if (position < 0) newLines.Add(BuildProductionLine(change, group, remainder));
                    else newLines[position] = newLines[position] with { RequiredQuantity = newLines[position].RequiredQuantity + remainder };
                }
                if (!changed) continue;
                var oldUpdate = new ProductionTrackingRecord(old.State with { Lines = oldLines }, old.RowVersion + 1);
                var nextUpdate = new ProductionTrackingRecord(next.State with { Lines = newLines }, next.RowVersion + 1);
                if (!await store.SaveTransferAsync(oldUpdate, old.RowVersion, nextUpdate, next.RowVersion, ct))
                    throw new PdmConflictException("生产需求已变更，请刷新后重新核对新版余额。");
                records[previous.Id] = oldUpdate;
                records[change.Id] = next = nextUpdate;
            }
        }
    }

    private async Task RequireAllocationReadyAsync(ProductionTrackingState state, IReadOnlyCollection<Guid> lineIds, CancellationToken ct)
    {
        if (state.Scope == ReleaseScope.Nameplate) return;
        var selected = lineIds.ToHashSet();
        var lines = state.Lines.Where(line => selected.Contains(line.Id)).ToArray();
        var releases = (await repository.ListReleasePackagesAsync(state.ProjectId, ct))
            .Where(p => p.State == ReleasePackageState.Published && TrackedScope(p.Scope))
            .OrderBy(p => p.PublishedAt).ThenBy(p => p.CreatedAt).ThenBy(p => p.Number, StringComparer.Ordinal).ToArray();
        var own = releases.FirstOrDefault(p => p.Id == state.ReleasePackageId)
            ?? throw new PdmConflictException("该发布包已失效，请刷新后重新选择。");
        if (lines.Any(line => line.SupersededByPackageId.HasValue))
            throw new PdmConflictException("该物料已升版，旧单不能重新分配，请按最新发布包操作。");
        if (releases.Any(p => p.Id != own.Id && p.PublishedAt >= own.PublishedAt && p.Scope != ReleaseScope.Nameplate))
        {
            // 暂停、线下或取消会阻止余额结转，但不能使旧版图纸重新可分配。
            foreach (var change in releases.Where(p => p.Scope == ReleaseScope.NonStandardSupplement &&
                p.Id != own.Id && p.PublishedAt >= own.PublishedAt))
            {
                if (!ReleaseQuantityComparison.PreviousPublishedPackages(change, releases).Any(p => p.Id == own.Id)) continue;
                var groups = RevisionGroups(change);
                if (lines.Any(line => groups.TryGetValue(line.MaterialKey, out var group) && line.Revision != group[0].Revision))
                    throw new PdmConflictException("该物料已升版，旧版余额尚未结转。请核对新版发布包的跟踪状态后再分配。");
            }
            var records = (await store.ListProjectAsync(state.ProjectId, ct)).ToDictionary(r => r.State.ReleasePackageId);
            var latest = DemandLimits(releases, records);
            if (lines.Any(line => ApplyLimit(line, latest) != line))
                throw new PdmConflictException("本次分配期间有效需求已发生变更，请刷新后按最新额度分配。");
        }
        var integrated = materials is null ? (bool?)null : (await materials.GetIntegrationConfigurationAsync(ct)).WriteEnabled;
        if (integrated == false || integrated is null && deliveryStore is null) return;
        foreach (var id in lines.Select(line => line.ReductionPackageId).OfType<Guid>().Append(own.Id).Distinct())
        {
            var receipt = deliveryStore is null ? null : await deliveryStore.FindAsync(id, ct);
            if (receipt is null)
            {
                if (integrated == true)
                    throw new PdmConflictException("该发布包尚未取得 U9 同步回执，请核对发布同步结果后再分配。");
                continue;
            }
            if (!receipt.State.RequiresU9) continue;
            if (!receipt.State.U9.TryGetValue(nameof(BomKind.NonStandard), out var result) || result.State != "Succeeded")
                throw new PdmConflictException($"发布包 {receipt.State.PackageNumber} 的非标件尚未完成 U9 回查，请核对发布同步结果后再分配。");
        }
    }
}
