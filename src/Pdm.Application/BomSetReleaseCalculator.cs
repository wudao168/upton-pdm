using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class BomSetReleaseCalculator
{
    public static IReadOnlyList<BomSetReleaseLine> Calculate(
        Guid projectId, BomKind kind, IReadOnlyList<BomItem> configuredItems, int sets, IReadOnlyList<ReleasePackage> history)
    {
        if (sets < 1) throw new PdmRuleException("本次按套发布至少需要 1 套。");
        var prior = ReadHistory(projectId, kind, configuredItems, history);
        return CalculateRows(kind, configuredItems, sets, prior);
    }

    // 供项目级待发布核对使用。仅未发布的套数使用当前配置，已发布部分仍按各自冻结版本计量。
    public static IReadOnlyList<BomSetReleaseLine> ProjectDemand(
        Guid projectId, BomKind kind, IReadOnlyList<BomItem> currentItems, BomSetConfigurations settings,
        IReadOnlyList<ReleasePackage> history, BomVersion? historicalVersion = null)
    {
        if (settings.BomChanged) throw new PdmConflictException("单套配置与当前 BOM 不一致，请更新配置后再核对需求。");
        var current = currentItems.Where(item => item.ProjectId == projectId && item.Kind == kind).ToDictionary(item => item.Id);
        var prior = ReadHistory(projectId, kind, currentItems, history);
        // 旧项目可能只有已发布版本。版本已覆盖的料号不能再次抵扣长交期提前量。
        if (prior.Baselines.Count == 0 && historicalVersion is { State: BomVersionState.Released }
            && historicalVersion.ProjectId == projectId && historicalVersion.Kind == kind)
        {
            var totals = BomReleaseAggregation.PriorQuantities(historicalVersion.Items.Select(item =>
                item with { Quantity = item.Quantity * Math.Max(1, historicalVersion.WholeSetMultiplier) }), currentItems);
            prior = prior with
            {
                BaselineTotals = totals,
                EarlyTotals = prior.EarlyTotals.Where(pair => totals.GetValueOrDefault(pair.Key) <= 0).ToDictionary()
            };
        }
        var counts = PdmWorkflowService.PublishedBomSetCounts(prior.Baselines, projectId, kind);
        var remaining = new Dictionary<Guid, decimal>();
        foreach (var configuration in settings.Configurations)
        {
            // 项目下调需求套数后，已经发布的批次仍用冻结单耗。催办只追加未发布套数，不能出现负需求。
            var sets = Math.Max(0, configuration.Sets - counts.GetValueOrDefault(configuration.Id));
            foreach (var row in configuration.Items)
            {
                if (!current.ContainsKey(row.BomItemId))
                    throw new PdmConflictException("配置中的物料与当前 BOM 不一致，请更新单套配置。");
                remaining[row.BomItemId] = remaining.GetValueOrDefault(row.BomItemId) + sets * row.Quantity;
            }
        }
        return CalculateRows(kind, remaining.Select(pair => current[pair.Key] with { Quantity = pair.Value }).ToArray(), 1, prior);
    }

    private static IReadOnlyList<BomSetReleaseLine> CalculateRows(BomKind kind, IReadOnlyList<BomItem> configuredItems,
        int sets, ReleaseQuantityComparison.History prior)
    {
        // 同一料号可被多种配置共用。换版后逐包累计原批次冻结用量，不把旧批次套数乘以新单耗。
        var batches = prior.Baselines.Where(package => package.SetSelection?.Configuration is not null)
            .SelectMany(package => FrozenRows(package, ReleaseQuantityComparison.FrozenItems(package, kind)))
            .Select(entry => entry.Item with { Quantity = entry.Row.BatchQuantity });
        var targets = BomReleaseAggregation.PriorQuantities(batches, configuredItems);
        return configuredItems.GroupBy(BomReleaseAggregation.MaterialKey)
            .Select(group =>
            {
                var item = group.First();
                var batch = group.Sum(row => row.Quantity) * sets;
                var target = targets.GetValueOrDefault(group.Key) + batch;
                var published = prior.PublishedQuantity(group.Key);
                var credit = Math.Min(target, published);
                return new BomSetReleaseLine(group.Key, item.DrawingNumber, item.Name, U9UnitCatalog.NormalizeBomUnit(item.Unit),
                    target, credit, target - credit, batch, published, group.Select(row => row.Id).Order().ToArray());
            }).ToArray();
    }

    public static IReadOnlyDictionary<string, decimal> PublishedQuantities(
        Guid projectId, BomKind kind, IReadOnlyList<BomItem> currentItems, IReadOnlyList<ReleasePackage> history)
    {
        var prior = ReadHistory(projectId, kind, currentItems, history);
        return prior.BaselineTotals.Keys.Union(prior.EarlyTotals.Keys)
            .ToDictionary(key => key, prior.PublishedQuantity, StringComparer.OrdinalIgnoreCase);
    }

    private static ReleaseQuantityComparison.History ReadHistory(
        Guid projectId, BomKind kind, IReadOnlyList<BomItem> currentItems, IReadOnlyList<ReleasePackage> history) =>
        ReleaseQuantityComparison.ReadHistory(kind, currentItems, history
            .Where(package => package.ProjectId == projectId && package.State == ReleasePackageState.Published
                && package.PublishedAt.HasValue));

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
