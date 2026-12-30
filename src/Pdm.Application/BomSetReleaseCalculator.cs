using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class BomSetReleaseCalculator
{
    public static IReadOnlyList<BomSetReleaseLine> Calculate(
        Guid projectId, BomKind kind, IReadOnlyList<BomItem> configuredItems, int sets, IReadOnlyList<ReleasePackage> history,
        BomVersion? historicalVersion = null)
    {
        if (sets < 1) throw new PdmRuleException("本次按套发布至少需要 1 套。");
        var prior = ReadHistory(projectId, kind, configuredItems, history, historicalVersion);
        return CalculateRows(kind, configuredItems, sets, prior, ReviewQuantities(projectId, kind, configuredItems, history, prior));
    }

    // 按套分批期间保留原批次用量。已发满后按当前配置展示增减需求，已发布量始终取实际快照。
    public static IReadOnlyList<BomSetReleaseLine> ProjectDemand(
        Guid projectId, BomKind kind, IReadOnlyList<BomItem> currentItems, BomSetConfigurations settings,
        IReadOnlyList<ReleasePackage> history, BomVersion? historicalVersion = null)
    {
        if (settings.BomChanged) throw new PdmConflictException("单套配置与当前 BOM 不一致，请更新配置后再核对需求。");
        var current = currentItems.Where(item => item.ProjectId == projectId && item.Kind == kind).ToDictionary(item => item.Id);
        var prior = ReadHistory(projectId, kind, currentItems, history, historicalVersion);
        var counts = PdmWorkflowService.PublishedBomSetCounts(prior.Baselines, projectId, kind);
        var remaining = new Dictionary<Guid, decimal>();
        var fullyIssued = settings.Configurations.Count > 0 && settings.Configurations.All(c =>
            c.Sets > 0 && counts.GetValueOrDefault(c.Id) == c.Sets);
        foreach (var configuration in settings.Configurations)
        {
            // 项目下调需求套数后，已经发布的批次仍用冻结单耗。催办只追加未发布套数，不能出现负需求。
            var sets = fullyIssued ? configuration.Sets : Math.Max(0, configuration.Sets - counts.GetValueOrDefault(configuration.Id));
            foreach (var row in configuration.Items)
            {
                if (!current.ContainsKey(row.BomItemId))
                    throw new PdmConflictException("配置中的物料与当前 BOM 不一致，请更新单套配置。");
                if (current[row.BomItemId].HistoricalOrigin is null)
                    remaining[row.BomItemId] = remaining.GetValueOrDefault(row.BomItemId) + sets * row.Quantity;
            }
        }
        // C 方案是项目总量。一个历史行不论配置数与套数只计一次。
        foreach (var item in current.Values.Where(item => item.HistoricalOrigin is not null))
            remaining[item.Id] = item.Quantity;
        return CalculateRows(kind, remaining.Select(pair => current[pair.Key] with { Quantity = pair.Value }).ToArray(), 1, prior,
            ReviewQuantities(projectId, kind, currentItems, history, prior), fullyIssued);
    }

    private static IReadOnlyList<BomSetReleaseLine> CalculateRows(BomKind kind, IReadOnlyList<BomItem> configuredItems,
        int sets, ReleaseQuantityComparison.History prior, IReadOnlyDictionary<string, decimal> reviewing, bool fullTarget = false)
    {
        // 同一料号可被多种配置共用。换版后逐包累计原批次冻结用量，不把旧批次套数乘以新单耗。
        var targets = fullTarget ? new Dictionary<string, decimal>() :
            BomReleaseAggregation.PriorQuantities(IssuedBatches(kind, prior.Baselines), configuredItems);
        return configuredItems.Where(row => !row.IsHistoricalRestricted).GroupBy(BomReleaseAggregation.MaterialKey)
            .Select(group =>
            {
                var item = group.First();
                var batch = group.Sum(row => row.TotalDemand(sets));
                var target = targets.GetValueOrDefault(group.Key) + batch;
                var published = prior.PublishedQuantity(group.Key);
                var credit = Math.Min(target, published);
                var inReview = reviewing.GetValueOrDefault(group.Key);
                // 无审批占用时保留旧算式的小数位，避免未变化的草稿预览摘要失效。
                var pending = inReview == 0 ? target - credit : Math.Max(0, target - published - inReview);
                return new BomSetReleaseLine(group.Key, item.DrawingNumber, item.Name, U9UnitCatalog.NormalizeBomUnit(item.Unit),
                    target, credit, pending, batch, published, group.Select(row => row.Id).Order().ToArray())
                    { InReviewQuantity = inReview };
            }).ToArray();
    }

    // 从最近的基线往前读。按物料调整后的累计值取代该组更早的批次，其他组继续按各自原始用量累计。
    private static IEnumerable<BomItem> IssuedBatches(BomKind kind, IReadOnlyList<ReleasePackage> baselines)
    {
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in baselines)
        {
            if (package.SetSelection?.Configuration is not null)
            {
                foreach (var (row, item) in FrozenRows(package, ReleaseQuantityComparison.FrozenDemandItems(package, kind)))
                    if (!replaced.Contains(BomReleaseAggregation.MaterialKey(item)))
                        yield return item with { Quantity = row.BatchQuantity };
            }
            else if (package.SetSelection?.AdjustedSetRevision is not null)
            {
                var selected = package.SelectedBomItemIds.ToHashSet();
                foreach (var group in ReleaseQuantityComparison.FrozenDemandItems(package, kind)
                             .GroupBy(BomReleaseAggregation.MaterialKey, StringComparer.OrdinalIgnoreCase))
                {
                    if (!group.Any(item => selected.Contains(item.Id)) || !replaced.Add(group.Key)) continue;
                    foreach (var item in group) yield return item with { Quantity = package.DemandQuantity(item) };
                }
            }
        }
    }

    public static IReadOnlyDictionary<string, decimal> PublishedQuantities(
        Guid projectId, BomKind kind, IReadOnlyList<BomItem> currentItems, IReadOnlyList<ReleasePackage> history)
    {
        var prior = ReadHistory(projectId, kind, currentItems, history);
        return prior.BaselineTotals.Keys.Union(prior.EarlyTotals.Keys)
            .ToDictionary(key => key, prior.PublishedQuantity, StringComparer.OrdinalIgnoreCase);
    }

    private static ReleaseQuantityComparison.History ReadHistory(
        Guid projectId, BomKind kind, IReadOnlyList<BomItem> currentItems, IReadOnlyList<ReleasePackage> history,
        BomVersion? historicalVersion = null)
    {
        var prior = ReleaseQuantityComparison.ReadHistory(kind, currentItems, history
            .Where(package => package.ProjectId == projectId && package.State == ReleasePackageState.Published
                && package.PublishedAt.HasValue));
        // 旧项目可能只有已发布版本。版本已覆盖的料号不能再次抵扣长交期提前量。
        if (prior.Baselines.Count != 0 || historicalVersion is not { State: BomVersionState.Released }
            || historicalVersion.ProjectId != projectId || historicalVersion.Kind != kind) return prior;
        var totals = BomReleaseAggregation.PriorQuantities(historicalVersion.Items.Select(item =>
            item with { Quantity = item.TotalDemand(historicalVersion.WholeSetMultiplier) }), currentItems);
        return prior with
        {
            BaselineTotals = totals,
            EarlyTotals = prior.EarlyTotals.Where(pair => totals.GetValueOrDefault(pair.Key) <= 0).ToDictionary()
        };
    }

    private static IReadOnlyDictionary<string, decimal> ReviewQuantities(Guid projectId, BomKind kind,
        IReadOnlyList<BomItem> current, IReadOnlyList<ReleasePackage> history, ReleaseQuantityComparison.History prior)
    {
        var reviewing = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var increments = new List<BomItem>();
        foreach (var package in history.Where(p => p.ProjectId == projectId && BomReleaseLock.ActiveStates.Contains(p.State))
                     .DistinctBy(p => p.Id))
        {
            var scope = BomReleaseLock.From(package);
            if (!scope.Covers(kind) || package.SelectedBomItemIds.Count == 0 && package.ConfirmedRemovedBomItemIds.Count > 0)
                continue;
            var frozen = ReleaseQuantityComparison.FrozenDemandItems(package, kind).Where(item => item.ProjectId == projectId
                && (item.Kind == kind || kind == BomKind.NonStandard && item.Kind == BomKind.Mechanical)).ToArray();
            bool Selected(BomItem item) => package.SelectedBomItemIds.Count == 0 || scope.ItemIds.Contains(item.Id);
            // 配置行已冻结本批净增量。长交期也直接按本次申请量占用，不再减去之前的批次。
            if (package.SetSelection?.Configuration is not null)
            {
                foreach (var (row, item) in FrozenRows(package, frozen))
                    if (row.Quantity > 0 && Selected(item)) increments.Add(item with { Quantity = row.Quantity });
                continue;
            }
            if (package.Scope is ReleaseScope.StandardLongLead or ReleaseScope.NonStandardLongLead or ReleaseScope.ElectricalLongLead)
            {
                increments.AddRange(frozen.Where(Selected).Select(item => item with { Quantity = package.DemandQuantity(item) }));
                continue;
            }
            // 正式/增补包按累计量冻结。同料未选实例留在基线中一起对比，其余随包携带的物料不占用。
            var keys = frozen.Where(Selected).Select(BomReleaseAggregation.MaterialKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var targets = BomReleaseAggregation.PriorQuantities(
                frozen.Where(item => keys.Contains(BomReleaseAggregation.MaterialKey(item)))
                    .Select(item => item with { Quantity = package.DemandQuantity(item) }), current);
            foreach (var (key, target) in targets)
            {
                var added = target - prior.PublishedQuantity(key);
                if (added > 0) reviewing[key] = reviewing.GetValueOrDefault(key) + added;
            }
        }
        foreach (var (key, added) in BomReleaseAggregation.PriorQuantities(increments, current))
            if (added > 0) reviewing[key] = reviewing.GetValueOrDefault(key) + added;
        return reviewing;
    }

    // 非标件在终审时可能才分配正式料号。按冻结实例找回真实料号，保留送审时的预览记录。
    internal static IEnumerable<(BomSetReleaseLine Row, BomItem Item)> FrozenRows(
        ReleasePackage package, IReadOnlyList<BomItem> frozen)
    {
        if (package.SetSelection?.Configuration is not { } configuration) yield break;
        var byId = frozen.ToDictionary(item => item.Id);
        foreach (var row in configuration.Rows)
        {
            if (row.SourceBomItemIds.Count == 0 || !byId.TryGetValue(row.SourceBomItemIds[0], out var first))
                throw new PdmConflictException($"发布包 {package.Number} 的配置物料缺少冻结明细，请核对原发布记录。");
            var key = BomReleaseAggregation.MaterialKey(first);
            if (row.SourceBomItemIds.Any(id => !byId.TryGetValue(id, out var item) || BomReleaseAggregation.MaterialKey(item) != key))
                throw new PdmConflictException($"发布包 {package.Number} 的配置物料与冻结料号或单位不一致，请核对原发布记录。");
            yield return (row, first);
        }
    }
}
